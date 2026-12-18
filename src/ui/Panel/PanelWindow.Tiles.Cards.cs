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
        static int RenderCompare(AppItem a, AppItem b)
        {
            int c = b.Usage.CompareTo(a.Usage);
            if (c != 0) return c;
            c = b.LastUsed.CompareTo(a.LastUsed);
            if (c != 0) return c;
            return string.Compare(a.Name, b.Name, System.Globalization.CultureInfo.GetCultureInfo("zh-CN"), System.Globalization.CompareOptions.None);
        }


        /// <summary>
        /// 磁贴上显示的名字。
        ///
        /// **商店应用加 `·商店` 后缀**，用来区分同名的桌面版和商店版
        /// （实测有 28 组同名并存，如 `Google Chrome` 桌面版 + 商店版）。
        ///
        /// 为什么只改显示名、不改 AppItem.Name：
        ///   · Name 参与去重（名称+发布者匹配）、usage.json 记录、搜索匹配
        ///   · 改了会破坏已有数据的一致性（用户明确要求"不修改原始 Name"）
        ///   · 显示是纯视觉层的事，隔离在这里最安全
        ///
        /// 后缀用中点 `·` 而不是括号：中点在视觉上更轻，
        /// 且不会让磁贴名字变得太长（磁贴宽度只有 88px）。
        /// </summary>
        static string DisplayNameOf(AppItem a)
        {
            try
            {
                if (a == null) return "";
                string name = LaunchEntries.Label(a);
                if (HasStoreLabel(a))
                    return name + " ·商店";
                return name;
            }
            catch { return a == null ? "" : (a.Name ?? ""); }
        }


        /// <summary>
        /// 磁贴 ToolTip：正常应用就是显示名；低价值应用再补一行「低价值：原因」。
        ///
        /// 为什么要这一行：磁贴只是变淡（Opacity 0.45），用户看不出**为什么**，
        /// 唯一的线索是右键菜单。把原因写在悬停提示里，不用点开任何东西就能知道
        /// 是"名称命中关键词"还是"这个快捷方式已经失效了"——后者用户可能需要处理。
        /// </summary>
        static string TileToolTipOf(AppItem a)
        {
            try
            {
                // 磁贴改成双击启动后，单看界面看不出这个变化，
                // 单击没反应会像坏了 —— 所以在提示里写明。
                const string hint = "\n双击启动";

                string name = DisplayNameOf(a);
                if (a == null || !a.LowValue) return name + hint + (LaunchEntries.IsCustom(a) ? "\n" + a.LaunchExecutable + "\n参数：" + a.LaunchArguments : "\n" + LaunchEntries.Target(a))
                    + (a != null && a.HasCompanionCandidate ? "\n发现配套入口，点击 + 核对后添加" : "");

                string detail = a.LowValueDetail;
                if (string.IsNullOrWhiteSpace(detail))
                {
                    // 兜底：老数据/手动标记没写 Detail 时给一句能看的说明
                    detail = a.LowValueReason == LowValueReason.ManualMarked
                        ? "已手动标记"
                        : "被规则判为低价值";
                }
                return name + "\n低价值：" + detail + hint;
            }
            catch { return DisplayNameOf(a); }
        }


        Border MakeTile(AppItem a, int generation)
        {
            Border b = new Border();
            b.Width = TileWidthPx;
            b.Height = TileHeightPx;
            b.CornerRadius = new CornerRadius(Ui.R.Sm);
            b.Margin = new Thickness(2);
            b.Background = Brushes.Transparent;
            b.BorderBrush = Brushes.Transparent;
            b.BorderThickness = new Thickness(2);
            b.Cursor = Cursors.Hand;
            b.ToolTip = TileToolTipOf(a);

            // ★ 低价值条目变淡（沉底排序在 AllAppsSorted 里做）
            // 0.45 足够看出"这个不太重要"，又不至于看不清名字
            if (a != null && a.LowValue && !Ui.HasAutomaticPalette) b.Opacity = 0.45;

            StackPanel sp = new StackPanel();
            sp.VerticalAlignment = VerticalAlignment.Center;

            // 图标容器：悬停放大作用在它上面，而不是磁贴本身。
            // 为什么：磁贴放大（96x90 -> 更大）会让 WrapPanel 重新排版，
            // 鼠标附近的磁贴会跳位、闪烁；图标用 RenderTransform 放大则完全不碰布局。
            // RenderTransformOrigin 设成中心，所以放大会从正中向四周扩。
            //
            // 用 TransformGroup 组合「缩放 + 位移」两个变换：
            //   · 缩放 → 悬停时图标变大（1.0 → 1.25）
            //   · 位移 → 悬停上浮（0 → -4px）+ 点击弹跳（0 → -6px → 0）
            // 两者独立，可以同时进行；若只用一个 ScaleTransform 就没法做上浮。
            ScaleTransform iconScale = new ScaleTransform(1.0, 1.0);
            TranslateTransform iconLift = new TranslateTransform(0, 0);
            TransformGroup iconTrans = new TransformGroup();
            iconTrans.Children.Add(iconScale);
            iconTrans.Children.Add(iconLift);

            // 所有磁贴先用轻量首字占位。即使进程缓存已经有图，也只在磁贴
            // 进入视口附近后才把 ImageSource 挂到可视树，避免缓存淘汰后仍被
            // 上百个离屏 Image 控件强引用。
            FrameworkElement iconVisual = MakeTileIconPlaceholder(a);

            iconVisual.RenderTransformOrigin = new Point(0.5, 0.5);
            iconVisual.RenderTransform = iconTrans;

            // 图标外面套一层固定尺寸 Grid，保证占位图与真实图标切换时不改布局。
            Grid iconBox = new Grid();
            iconBox.Width = IconSizePx;
            iconBox.Height = IconSizePx;
            iconBox.HorizontalAlignment = HorizontalAlignment.Center;
            iconBox.Margin = new Thickness(0, 0, 0, Ui.S.Xs);
            iconBox.Children.Add(iconVisual);

            tileIconStates[iconBox] = new TileIconState
            {
                App = a,
                Box = iconBox,
                Visual = iconVisual,
                Transform = iconTrans,
                Generation = generation
            };

            sp.Children.Add(iconBox);
            iconBox.Opacity = a != null && a.LowValue && Ui.HasAutomaticPalette ? 0.45 : 1.0;

            TextBlock name = new TextBlock();
            name.Text = LaunchEntries.IsCustom(a) || !string.IsNullOrEmpty(a.DisplayQualifier) ? a.Name : DisplayNameOf(a); name.Tag = "app-name";
            name.FontFamily = Ui.YaHei;
            name.FontSize = 11.5;
            name.Foreground = Ui.Fg;
            name.TextWrapping = TextWrapping.Wrap;
            name.TextAlignment = TextAlignment.Center;
            name.LineHeight = 15;
            name.LineStackingStrategy = LineStackingStrategy.BlockLineHeight;
            name.TextTrimming = TextTrimming.CharacterEllipsis;
            name.MaxWidth = 88;
            name.MaxHeight = 30;

            Border nameClip = new Border();
            nameClip.MaxHeight = 30;
            nameClip.ClipToBounds = true;
            nameClip.Child = name;
            nameClip.HorizontalAlignment = HorizontalAlignment.Center;
            sp.Children.Add(nameClip);
            {
                bool qualified = LaunchEntries.IsCustom(a) || !string.IsNullOrEmpty(a.DisplayQualifier);
                if (qualified) { name.MaxHeight = 15; nameClip.MaxHeight = 15; }
                TextBlock purpose = Ui.T(LaunchEntries.IsCustom(a) ? a.EntryPurpose : a.DisplayQualifier, 11.5, Ui.Fg); purpose.Tag = "entry-purpose";
                purpose.TextAlignment = TextAlignment.Center; purpose.TextTrimming = TextTrimming.CharacterEllipsis;
                purpose.MaxWidth = 88; purpose.MaxHeight = 15; purpose.ToolTip = purpose.Text;
                purpose.Visibility = qualified ? Visibility.Visible : Visibility.Collapsed;
                sp.Children.Add(purpose);
            }

            b.Child = sp;
            UpdateCommonPinBadge(b, a);
            UpdateCompanionBadge(b, a);
            UpdateEntryVariantBadge(b, a);
            if (a.EntryVariants != null && a.EntryVariants.Count >= 2)
            {
                string tip = Convert.ToString(b.ToolTip);
                string extra = "共 " + a.EntryVariants.Count + " 个入口 · 默认：" + (string.IsNullOrEmpty(a.DefaultEntryLabel) ? "原版" : a.DefaultEntryLabel) + "（右键可切换）";
                b.ToolTip = string.IsNullOrEmpty(tip) ? extra : tip + "\n" + extra;
            }
            Point downPt = new Point();
            bool tileDrag = false;
            // 本次按下的连击数，供松手时判定「双击启动」。
            // 在 Down 里取：Down 一定先于 Up 到达，用它更稳。
            int downClickCount = 0;
            b.MouseEnter += delegate
            {
                if (!ReferenceEquals(b, selectedTile)) b.Background = Ui.TileHover;
                // 悬停：放大 + 上浮（参考 GlassBoard 的 Dock 悬停）。
                // 只动 RenderTransform，不触发布局重排。
                if (!Ui.ReducedMotion)
                {
                    iconScale.BeginAnimation(ScaleTransform.ScaleXProperty, IconZoomIn);
                    iconScale.BeginAnimation(ScaleTransform.ScaleYProperty, IconZoomIn);
                    iconLift.BeginAnimation(TranslateTransform.YProperty, IconLiftUp);
                }
            };
            b.MouseLeave += delegate
            {
                if (!ReferenceEquals(b, selectedTile)) b.Background = Brushes.Transparent;
                if (!Ui.ReducedMotion)
                {
                    iconScale.BeginAnimation(ScaleTransform.ScaleXProperty, IconZoomOut);
                    iconScale.BeginAnimation(ScaleTransform.ScaleYProperty, IconZoomOut);
                    iconLift.BeginAnimation(TranslateTransform.YProperty, IconLiftDown);
                }
            };
            b.MouseLeftButtonDown += delegate(object s, MouseButtonEventArgs e)
            {
                CancelTileDrag();
                downPt = e.GetPosition(tilePanel);
                tileDrag = false;
                downClickCount = e.ClickCount;
                // 按下态：补全"静止/悬停/按下"三态。
                // 点一个启动稍慢的应用时，用户能看到"按下去了"，
                // 不会怀疑是没点中。
                if (!ReferenceEquals(b, selectedTile)) b.Background = Ui.TilePressed;

                // 高频操作只给短促按压反馈，不用弹跳拖慢体感。
                if (!Ui.ReducedMotion)
                    iconLift.BeginAnimation(TranslateTransform.YProperty, IconPress);

                // 鼠标点击磁贴时，键盘选中跟随到它，方向键从当前位置继续
                SelectTile(renderedApps.IndexOf(a), false);
                try { b.CaptureMouse(); } catch { }
            };
            b.MouseMove += delegate(object s, MouseEventArgs e)
            {
                if (e.LeftButton != MouseButtonState.Pressed || !b.IsMouseCaptured) return;
                Point p = e.GetPosition(tilePanel);

                // 使用 Windows 的系统拖动阈值，尊重用户鼠标设置并避免轻微手抖误拖。
                if (!tileDrag &&
                    (Math.Abs(p.X - downPt.X) >= SystemParameters.MinimumHorizontalDragDistance ||
                     Math.Abs(p.Y - downPt.Y) >= SystemParameters.MinimumVerticalDragDistance))
                {
                    tileDrag = true;
                    dragSourceApp = a;
                    dragSourceTile = b;
                    b.Opacity = 0.25;          // 原位磁贴变淡，当"占位幽灵"
                    b.Cursor = Cursors.SizeAll;
                    // 拖动时取消悬停放大，否则原位磁贴又大又淡，很怪
                    iconScale.BeginAnimation(ScaleTransform.ScaleXProperty, IconZoomOut);
                    iconScale.BeginAnimation(ScaleTransform.ScaleYProperty, IconZoomOut);
                    iconLift.BeginAnimation(TranslateTransform.YProperty, IconLiftDown);

                    // 抓取点：鼠标相对磁贴左上角的偏移，
                    // 这样浮层不会在开始拖动瞬间"跳"到鼠标中心
                    Point local = tilePanel.TranslatePoint(downPt, b);
                    dragGrabOffset = local;

                    BeginDragVisual();
                    ShowDragGhost(a, p);
                    Ui.Log("DragStart " + a.Name);
                }

                if (tileDrag)
                {
                    // 浮层跟随鼠标（每帧只改 Transform，不碰布局）
                    MoveDragGhost(p);
                    // 落点计算 + 插入线；周围磁贴保持静止，避免跨行批量动画卡顿
                    UpdateDragPreview(p);
                }
            };
            b.MouseLeftButtonUp += delegate(object s, MouseButtonEventArgs e)
            {
                bool releasedDrag = tileDrag;
                if (releasedDrag) UpdateDragPreview(e.GetPosition(tilePanel));
                tileDrag = false;
                try { b.ReleaseMouseCapture(); } catch { }
                if (!releasedDrag) UpdateTilePresentation(b, a);
                b.Cursor = Cursors.Hand;
                // 松开：回到悬停态（鼠标还在磁贴上），而不是透明 ——
                // 否则刚点完会闪一下，像"点完就灭了"
                if (!ReferenceEquals(b, selectedTile)) b.Background = Ui.TileHover;

                // 松手后的三条出口：拖完 → 提交排序；双击 → 启动；其余 → 只选中。
                //
                // ★ 这里从「无条件 Launch」改成了「双击才 Launch」：
                //   磁贴原本一按一松就启动，用户想拖动排序时手指一按程序就开了，
                //   排序根本做不成。现在与桌面图标、资源管理器一致 ——
                //   单击只选中（键盘方向键从这里接着走），双击才启动。
                //   判定逻辑在 core 的 TileClickAction 里，可单测穷举。
                TileClickAction.Action act = TileClickAction.Resolve(releasedDrag, downClickCount);
                if (act == TileClickAction.Action.Select && settings != null && settings.SingleClickLaunch && downClickCount == 1)
                    act = TileClickAction.Action.Launch;

                if (act == TileClickAction.Action.Drop)
                {
                    tileDrag = false;
                    // 先取 insertIndex，再同步提交排列并让浮层落入最终格。
                    //
                    // 第一版写反了 —— EndDragVisual 把 insertIndex 重置成 -1，
                    // CommitDrag 拿到的永远是 -1，拖拽完全不生效（实测日志
                    // "CommitDrag ... target=-1" 而 DragPreview 明明算出了 idx=2）。
                    int target = insertIndex;

                    // 收起插入标记，但**保留浮层**做一次落入动画
                    EndDragVisualKeepGhost();

                    // 松手即提交；浮层与周围磁贴同时衔接到最终排列
                    DropDragGhost(a, target);
                }
                else if (act == TileClickAction.Action.Launch)
                {
                    Launch(a);
                }
                // else：单击只保留选中态。按下时 SelectTile 已经做过了，
                // 这里不需要再做任何事 —— 也**不要**去清 selectedTile，
                // 否则单击完键盘方向键就没有起点了。
            };
            b.LostMouseCapture += delegate
            {
                if (!tileDrag) return;
                tileDrag = false;
                downClickCount = 0;
                CancelTileDrag();
            };
            b.MouseRightButtonDown += delegate { SelectTile(renderedApps.IndexOf(a), false); };
            b.MouseRightButtonUp += delegate(object sender, MouseButtonEventArgs e)
            {
                e.Handled = true;
                ShowTileMenu(a, b);
            };
            return b;
        }


        FrameworkElement MakeTileIconImage(ImageSource icon)
        {
            Image img = new Image();
            img.Source = icon;
            img.Width = IconSizePx;
            img.Height = IconSizePx;
            img.HorizontalAlignment = HorizontalAlignment.Center;
            img.VerticalAlignment = VerticalAlignment.Center;
            RenderOptions.SetBitmapScalingMode(img, BitmapScalingMode.HighQuality);
            return img;
        }


        FrameworkElement MakeTileIconPlaceholder(AppItem a)
        {
            Border ph = new Border();
            ph.Width = IconSizePx;
            ph.Height = IconSizePx;
            ph.CornerRadius = new CornerRadius(Ui.R.Sm);
            ph.Background = Ui.AccentSoft;
            ph.HorizontalAlignment = HorizontalAlignment.Center;
            ph.VerticalAlignment = VerticalAlignment.Center;
            string initial = a == null || string.IsNullOrEmpty(a.Name) ? "?" : a.Name.Substring(0, 1);
            TextBlock init = Ui.T(initial, 14.5, Ui.AccentText, FontWeights.SemiBold);
            init.HorizontalAlignment = HorizontalAlignment.Center;
            init.VerticalAlignment = VerticalAlignment.Center;
            ph.Child = init;
            return ph;
        }


        void QueueTileIcon(TileIconState state)
        {
            if (state == null || state.App == null || state.RequestPending) return;
            state.RequestPending = true;
            string path = LaunchEntries.Icon(state.App);
            int generation = state.Generation;
            FrameworkElement expectedVisual = state.Visual;

            AppIcons.GetAsync(path, delegate(ImageSource loaded)
            {
                if (panelClosed || generation != tileRenderGeneration) return;
                try
                {
                    Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Background,
                        new Action(delegate
                        {
                            try
                            {
                                if (panelClosed || generation != tileRenderGeneration) return;
                                TileIconState current;
                                if (!tileIconStates.TryGetValue(state.Box, out current)) return;
                                if (!ReferenceEquals(current, state)) return;
                                state.RequestPending = false;
                                state.Unavailable = loaded == null;
                                if (!state.WantsImage || loaded == null) return;
                                if (!ReferenceEquals(state.Visual, expectedVisual)) return;
                                if (!state.Box.Children.Contains(expectedVisual)) return;

                                FrameworkElement image = MakeTileIconImage(loaded);
                                image.RenderTransformOrigin = new Point(0.5, 0.5);
                                image.RenderTransform = state.Transform;

                                int index = state.Box.Children.IndexOf(expectedVisual);
                                state.Box.Children.Remove(expectedVisual);
                                state.Box.Children.Insert(Math.Max(0, index), image);
                                state.Visual = image;
                            }
                            catch { }
                        }));
                }
                catch { }
            });
        }


        /// <summary>合并布局/滚动造成的密集请求，每个 Dispatcher 周期最多刷新一次。</summary>
        void ScheduleViewportIconRefresh()
        {
            if (viewportIconRefreshScheduled || panelClosed) return;
            try { if (viewportIconIdleTimer != null) viewportIconIdleTimer.Stop(); } catch { }
            viewportIconRefreshScheduled = true;
            try
            {
                Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Loaded,
                    new Action(delegate
                    {
                        viewportIconRefreshScheduled = false;
                        RefreshViewportTileIcons();
                    }));
            }
            catch { viewportIconRefreshScheduled = false; }
        }


        /// <summary>
        /// 滚动期间只移动现有视觉内容；停止 120ms 后才切换远近图标。
        /// 视口前后一屏已经预取，因此短暂延后不会让正常滚动露出空白。
        /// </summary>
        void ScheduleViewportIconRefreshAfterScroll()
        {
            if (panelClosed) return;
            try
            {
                if (viewportIconIdleTimer == null)
                {
                    viewportIconIdleTimer = new DispatcherTimer(
                        DispatcherPriority.Background, Dispatcher);
                    viewportIconIdleTimer.Interval = TimeSpan.FromMilliseconds(120);
                    viewportIconIdleTimer.Tick += delegate
                    {
                        viewportIconIdleTimer.Stop();
                        ScheduleViewportIconRefresh();
                    };
                }
                viewportIconIdleTimer.Stop();
                viewportIconIdleTimer.Start();
            }
            catch { }
        }


        /// <summary>内容区滚轮：保留方向与系统行数，只改变呈现为短促像素滚动。</summary>
        void OnContentPreviewMouseWheel(object sender, MouseWheelEventArgs e)
        {
            try
            {
                if (e == null || e.Delta == 0) return;
                if (WheelCameFromNestedScrollViewer(e.OriginalSource as DependencyObject)) return;
                if (StartSmoothWheelScroll(e.Delta)) e.Handled = true;
            }
            catch { }
        }


        /// <summary>子控件有自己的 ScrollViewer 时，让子控件保留滚轮。</summary>
        bool WheelCameFromNestedScrollViewer(DependencyObject source)
        {
            DependencyObject node = source;
            while (node != null && !ReferenceEquals(node, contentScroll))
            {
                ScrollViewer nested = node as ScrollViewer;
                if (nested != null) return true;
                try { node = VisualTreeHelper.GetParent(node); }
                catch { node = null; }
            }
            return false;
        }


        /// <summary>
        /// 每个标准滚轮刻度对应的像素距离。默认 Windows 设置是 3 行，
        /// 这里按 24px/行计算为 72px；“一次滚动一页”仍遵从系统设置。
        /// 高精度触控板产生的小 Delta 会按比例保留，不强行凑整格。
        /// </summary>
        double WheelPixelsPerNotch()
        {
            int lines = 3;
            try { lines = SystemParameters.WheelScrollLines; } catch { }
            if (lines < 0)
            {
                double viewport = contentScroll == null ? 0 : contentScroll.ViewportHeight;
                if (viewport <= 1 && contentScroll != null) viewport = contentScroll.ActualHeight;
                return Math.Max(48, viewport * 0.85);
            }
            if (lines == 0) return 0;
            return Math.Max(24, Math.Min(8, lines) * 24.0);
        }


        /// <summary>开始或续接一次平滑滚动；到边界时返回 false，让外层保留事件语义。</summary>
        bool StartSmoothWheelScroll(int delta)
        {
            if (contentScroll == null || delta == 0 || contentScroll.ScrollableHeight <= 0) return false;

            double step = WheelPixelsPerNotch();
            if (step <= 0) return false; // 系统设置为“一次滚动 0 行”

            double current = contentScroll.VerticalOffset;
            double movement = -(delta / 120.0) * step;
            bool continuesDirection = smoothScrollActive
                && Math.Sign(smoothScrollTarget - current) == Math.Sign(movement);
            // 同方向滚轮累加目标，快速滚动不会每次从头只走一小步；反向时
            // 立即以当前画面为起点掉头，不能先追完旧目标再回来。
            double baseOffset = continuesDirection ? smoothScrollTarget : current;
            double target = baseOffset + movement;
            target = Math.Max(0, Math.Min(contentScroll.ScrollableHeight, target));
            if (Math.Abs(target - current) < 0.1 && Math.Abs(target - baseOffset) < 0.1)
            {
                if (smoothScrollActive && !continuesDirection)
                {
                    StopSmoothScroll(false);
                    smoothScrollTarget = current;
                    return true;
                }
                return false;
            }

            if (Ui.ReducedMotion)
            {
                StopSmoothScroll(false);
                smoothScrollTarget = target;
                contentScroll.ScrollToVerticalOffset(target);
                return true;
            }

            smoothScrollFrom = current;
            smoothScrollTarget = target;
            smoothScrollStartedAt = Stopwatch.GetTimestamp();
            if (!smoothScrollActive)
            {
                smoothScrollActive = true;
                CompositionTarget.Rendering += OnSmoothScrollFrame;
            }
            return true;
        }


        /// <summary>渲染帧驱动的 140ms EaseOut；只在滚动期间订阅。</summary>
        void OnSmoothScrollFrame(object sender, EventArgs e)
        {
            try
            {
                if (!smoothScrollActive || contentScroll == null || panelClosed || !IsVisible)
                {
                    StopSmoothScroll(false);
                    return;
                }

                double elapsedMs = (Stopwatch.GetTimestamp() - smoothScrollStartedAt)
                    * 1000.0 / Stopwatch.Frequency;
                double t = Math.Max(0, Math.Min(1, elapsedMs / 140.0));
                double remain = 1.0 - t;
                double eased = 1.0 - remain * remain * remain;
                double offset = smoothScrollFrom
                    + (smoothScrollTarget - smoothScrollFrom) * eased;
                contentScroll.ScrollToVerticalOffset(offset);

                if (t >= 1.0 || Math.Abs(contentScroll.VerticalOffset - smoothScrollTarget) < 0.1)
                    StopSmoothScroll(true);
            }
            catch
            {
                StopSmoothScroll(false);
            }
        }


        void StopSmoothScroll(bool snapToTarget)
        {
            if (!smoothScrollActive) return;
            smoothScrollActive = false;
            try { CompositionTarget.Rendering -= OnSmoothScrollFrame; } catch { }
            if (snapToTarget && contentScroll != null)
            {
                try { contentScroll.ScrollToVerticalOffset(smoothScrollTarget); } catch { }
            }
        }


        /// <summary>
        /// 只保留视口前后一屏的真实图标。预取一屏能让连续滚动时图标在进入
        /// 可见区前完成解码；超过这个范围则恢复占位，释放 Image.Source 引用。
        /// </summary>
        void RefreshViewportTileIcons()
        {
            try
            {
                if (panelClosed || contentScroll == null || tilePanel == null) return;
                if (tilePanel.Visibility != Visibility.Visible) return;

                double viewport = contentScroll.ViewportHeight;
                if (viewport <= 1) viewport = contentScroll.ActualHeight;
                if (viewport <= 1) viewport = Math.Max(TileHeightPx * 2, ActualHeight);

                for (int i = 0; i < renderedTiles.Count; i++)
                {
                    Border tile = renderedTiles[i];
                    if (tile == null) continue;

                    TileIconState state;
                    if (!tileIconStatesByTile.TryGetValue(tile, out state) || state == null) continue;

                    bool near = false;
                    try
                    {
                        Point p = tile.TranslatePoint(new Point(0, 0), contentScroll);
                        double h = tile.ActualHeight > 0 ? tile.ActualHeight : TileHeightPx;
                        near = IsTileNearViewport(p.Y, h, viewport);
                    }
                    catch
                    {
                        // 尚未完成首轮布局时至少预取第一批，避免骨架停在占位状态。
                        near = i < TileRenderBatchSize;
                    }

                    SetTileIconWanted(state, near);
                }
            }
            catch { }
        }


        internal static bool IsTileNearViewport(double top, double height, double viewportHeight)
        {
            if (viewportHeight <= 0 || double.IsNaN(top) || double.IsInfinity(top)) return false;
            double bottom = top + Math.Max(1, height);
            return bottom >= -viewportHeight && top <= viewportHeight * 2;
        }


        void SetTileIconWanted(TileIconState state, bool wanted)
        {
            if (state == null) return;
            state.WantsImage = wanted;
            if (wanted)
            {
                if (!(state.Visual is Image) && !state.Unavailable) QueueTileIcon(state);
                return;
            }

            Image old = state.Visual as Image;
            if (old == null || state.Box == null) return;
            FrameworkElement placeholder = MakeTileIconPlaceholder(state.App);
            placeholder.RenderTransformOrigin = new Point(0.5, 0.5);
            placeholder.RenderTransform = state.Transform;
            int index = state.Box.Children.IndexOf(old);
            if (index < 0) return;
            state.Box.Children.RemoveAt(index);
            state.Box.Children.Insert(index, placeholder);
            state.Visual = placeholder;
        }

    }
}
