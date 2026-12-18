using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;

namespace Clover
{
    /// <summary>
    /// 「整理与隐藏」窗口的标签二：已隐藏的应用。
    ///
    /// ── 相对旧版的改动 ──
    ///
    ///   · 每项显示**应用图标**（后台取，先占位字形）
    ///   · 名称下方小字显示**隐藏原因**（手动隐藏 / 批量隐藏：xxx）
    ///   · 悬停显示**目标路径**
    ///   · 顶部**搜索框**（拼音 + 首字母，复用 Pinyin.Matches）
    ///   · 按隐藏原因**分组**，组标题带数量、可折叠，手动隐藏的组在最上面
    ///   · **多选** + 底部「恢复所选」；每组标题旁「恢复本组」；「全部恢复」需确认
    ///   · 恢复后**弹窗不关闭**，该行淡出，选中落到下一项，焦点留在列表
    ///   · 底部「例外名单(N)」折叠区
    ///   · 键盘：↑↓ 选择，Enter 恢复当前项，Esc 先清搜索
    ///
    /// ── 数据 ──
    ///
    /// 从 PanelWindow 拿隐藏应用快照 + HiddenApps 的原因信息。
    /// 恢复走 PanelWindow.SetAppHidden（内部写 hidden-apps.json + 刷新）。
    /// </summary>
    partial class HiddenAppsPage
    {
        static string GlyphOf(AppItem a)
        {
            try
            {
                if (a == null) return "\uE7C3";
                string src = a.Source ?? "";
                if (string.Equals(src, "Store", StringComparison.OrdinalIgnoreCase)) return "\uE719";
                return "\uE7C3";   // 通用应用字形
            }
            catch { return "\uE7C3"; }
        }

        /// <summary>
        /// 后台取图标，取到后在界面线程替换占位字形。
        /// 不阻塞弹窗打开。
        /// </summary>
        void LoadIconAsync(AppItem a, Image target, TextBlock glyph)
        {
            try
            {
                if (a == null || string.IsNullOrEmpty(a.Path) || target == null) return;

                string path = a.Path;
                WeakReference imageTarget = new WeakReference(target), glyphTarget = new WeakReference(glyph);
                var dispatcher = target.Dispatcher;
                AppIcons.GetAsync(path, delegate(ImageSource src)
                {
                    if (src == null) return;

                    try
                    {
                        if (dispatcher.HasShutdownStarted) return;
                        dispatcher.BeginInvoke((Action)delegate
                        {
                            try
                            {
                                Image current = imageTarget.Target as Image;
                                TextBlock placeholder = glyphTarget.Target as TextBlock;
                                if (current == null) return;
                                current.Source = src;
                                current.Visibility = Visibility.Visible;
                                if (placeholder != null) placeholder.Visibility = Visibility.Collapsed;
                            }
                            catch { }
                        });
                    }
                    catch { }
                });
            }
            catch { }
        }

        // ========== 选择 ==========

        void ToggleSelect(string pathKey)
        {
            try
            {
                if (string.IsNullOrEmpty(pathKey)) return;
                if (!selected.Remove(pathKey)) selected.Add(pathKey);
            }
            catch { }
        }

        void UpdateSelectionVisuals()
        {
            try
            {
                foreach (HiddenRow row in rows)
                {
                    if (row == null || row.Element == null) continue;
                    bool on = selected.Contains(row.PathKey);
                    row.Element.Background = on ? Ui.Hover : Brushes.Transparent;
                }
            }
            catch { }
        }

        /// <summary>当前焦点行在 rows 里的下标（没有选中 → -1）。</summary>
        int CurrentIndex()
        {
            try
            {
                for (int i = 0; i < rows.Count; i++)
                    if (rows[i] != null && selected.Contains(rows[i].PathKey)) return i;
                return -1;
            }
            catch { return -1; }
        }

        void MoveSelection(int delta)
        {
            try
            {
                if (rows.Count == 0) return;

                int cur = CurrentIndex();
                int next = cur < 0 ? 0 : Math.Max(0, Math.Min(rows.Count - 1, cur + delta));

                selected.Clear();
                if (rows[next] != null)
                {
                    selected.Add(rows[next].PathKey);
                    if (rows[next].Element != null) rows[next].Element.BringIntoView();
                }
                UpdateSelectionVisuals();
            }
            catch (Exception ex) { Ui.LogError(ex, "移动隐藏项选中"); }
        }

        // ========== 恢复 ==========

        void RestoreOne(AppItem a)
        {
            try
            {
                if (a == null || panel == null) return;

                int idx = -1;
                for (int i = 0; i < rows.Count; i++)
                    if (rows[i] != null && rows[i].Item == a) { idx = i; break; }

                // 该行淡出
                Border el = idx >= 0 ? rows[idx].Element : null;
                if (el != null)
                {
                    if (Ui.ReducedMotion)
                    {
                        el.BeginAnimation(UIElement.OpacityProperty, null);
                        el.Opacity = 0;
                    }
                    else
                    {
                        DoubleAnimation fade = new DoubleAnimation(1, 0, TimeSpan.FromMilliseconds(120));
                        el.BeginAnimation(UIElement.OpacityProperty, fade);
                    }
                }

                bool ok = panel.RestoreHidden(a);
                if (!ok) return;

                // 选中落到下一项
                string nextKey = null;
                if (idx >= 0)
                {
                    if (idx + 1 < rows.Count) nextKey = rows[idx + 1].PathKey;
                    else if (idx - 1 >= 0) nextKey = rows[idx - 1].PathKey;
                }

                Rebuild();

                selected.Clear();
                if (!string.IsNullOrEmpty(nextKey))
                {
                    foreach (HiddenRow r in rows)
                    {
                        if (r != null && string.Equals(r.PathKey, nextKey, StringComparison.OrdinalIgnoreCase))
                        {
                            selected.Add(r.PathKey);
                            break;
                        }
                    }
                }
                UpdateSelectionVisuals();

                // 焦点留在列表，不跳搜索框
                if (scroll != null) scroll.Focus();
            }
            catch (Exception ex) { Ui.LogError(ex, "恢复隐藏项"); }
        }

        void RestoreCurrent()
        {
            try
            {
                int idx = CurrentIndex();
                if (idx < 0 || idx >= rows.Count) return;
                RestoreOne(rows[idx].Item);
            }
            catch (Exception ex) { Ui.LogError(ex, "恢复当前隐藏项"); }
        }

        void RestoreSelected()
        {
            try
            {
                if (selected.Count == 0 || panel == null) return;

                List<AppItem> targets = new List<AppItem>();
                foreach (HiddenRow r in rows)
                {
                    if (r == null || r.Item == null) continue;
                    if (selected.Contains(r.PathKey)) targets.Add(r.Item);
                }
                if (targets.Count == 0) return;

                foreach (AppItem a in targets) panel.RestoreHidden(a);

                selected.Clear();
                Rebuild();
                if (scroll != null) scroll.Focus();
            }
            catch (Exception ex) { Ui.LogError(ex, "恢复所选隐藏项"); }
        }

        void RestoreGroup(string groupKey)
        {
            try
            {
                if (panel == null) return;

                List<AppItem> targets = new List<AppItem>();
                foreach (HiddenRow r in rows)
                {
                    if (r == null || r.Item == null) continue;
                    if (string.Equals(r.Reason.GroupKey, groupKey, StringComparison.OrdinalIgnoreCase))
                        targets.Add(r.Item);
                }
                if (targets.Count == 0) return;

                foreach (AppItem a in targets) panel.RestoreHidden(a);

                selected.Clear();
                Rebuild();
                if (scroll != null) scroll.Focus();
            }
            catch (Exception ex) { Ui.LogError(ex, "恢复本组隐藏项"); }
        }

        void RestoreAll()
        {
            try
            {
                if (panel == null) return;

                int n = panel.HiddenCount();
                if (n == 0) return;

                // ★ 确认框，默认焦点在「取消」
                MessageBoxResult r = MessageBox.Show(dlg,
                    "将恢复全部 " + n + " 个被隐藏的应用。\r\n\r\n"
                    + "（批量 / 建议 / 自动隐藏项会加入保留例外，下次不会再隐藏）",
                    AppBrand.Text("四叶草 · 全部恢复"),
                    MessageBoxButton.OKCancel, MessageBoxImage.Question,
                    MessageBoxResult.Cancel);

                if (r != MessageBoxResult.OK) return;

                panel.RestoreAllHidden();

                selected.Clear();
                Rebuild();
                if (scroll != null) scroll.Focus();
            }
            catch (Exception ex) { Ui.LogError(ex, "恢复全部隐藏项"); }
        }

        // ========== 状态与例外名单 ==========

        void UpdateStatus(int matched, int total)
        {
            try
            {
                if (statusText == null) return;

                if (matched == total)
                    statusText.Text = "共 " + total + " 个已隐藏" + (selected.Count > 0 ? "，已选 " + selected.Count + " 个" : "");
                else
                    statusText.Text = "匹配 " + matched + " / 共 " + total + " 个已隐藏"
                        + (selected.Count > 0 ? "，已选 " + selected.Count + " 个" : "");
            }
            catch { }
        }

        void RefreshExceptions()
        {
            try
            {
                if (exceptionHeader == null || exceptionHost == null || panel == null) return;

                List<string> ex = panel.BatchExceptionSnapshot();
                int n = ex == null ? 0 : ex.Count;

                if (exceptionTitle != null) exceptionTitle.Text = "例外名单 (" + n + ")";
                if (exceptionArrow != null) exceptionArrow.Text = exceptionCollapsed ? "\uE76C" : "\uE70D";
                System.Windows.Automation.AutomationProperties.SetName(exceptionHeader,
                    exceptionCollapsed ? "展开例外名单" : "收起例外名单");

                exceptionHost.Children.Clear();

                if (exceptionCollapsed || n == 0)
                {
                    exceptionHost.Visibility = Visibility.Collapsed;
                    return;
                }

                exceptionHost.Visibility = Visibility.Visible;

                foreach (string key in ex)
                {
                    Grid g = new Grid();
                    g.Margin = new Thickness(0, 1, 0, 1);
                    g.ColumnDefinitions.Add(new ColumnDefinition());
                    g.ColumnDefinitions.Add(new ColumnDefinition());
                    g.ColumnDefinitions[0].Width = new GridLength(1, GridUnitType.Star);
                    g.ColumnDefinitions[1].Width = GridLength.Auto;

                    TextBlock t = Ui.T(key, 10, Ui.Sub);
                    t.TextTrimming = TextTrimming.CharacterEllipsis;
                    t.ToolTip = "保留例外：批量隐藏和建议隐藏都会跳过。\n" + key;
                    t.VerticalAlignment = VerticalAlignment.Center;
                    Grid.SetColumn(t, 0);
                    g.Children.Add(t);

                    string captured = key;
                    Button del = Chip("取消", false, delegate
                    {
                        try
                        {
                            if (panel != null) panel.RemoveBatchException(captured);
                            RefreshExceptions();
                        }
                        catch (Exception ex2) { Ui.LogError(ex2, "取消例外"); }
                    });
                    del.Height = 20;
                    del.Padding = new Thickness(8, 0, 8, 0);
                    Grid.SetColumn(del, 1);
                    g.Children.Add(del);

                    exceptionHost.Children.Add(g);
                }
            }
            catch (Exception ex) { Ui.LogError(ex, "刷新例外名单"); }
        }

        /// <summary>
        /// 「隐藏用不到的」：原右键菜单的级联子菜单，现在是一个按钮 + 弹出选择。
        ///
        /// 内容与原菜单一致：
        ///   · 隐藏全部「系统工具」
        ///   · 隐藏全部「工具/命令行」
        ///   · 取消隐藏全部
        /// </summary>
        void ShowHideTools()
        {
            try
            {
                if (panel == null) return;

                ContextMenu cm = new ContextMenu();

                foreach (string cat in new string[] { "系统工具", Catalog.ToolCategory })
                {
                    string c = cat;
                    MenuItem one = new MenuItem();
                    one.Header = "隐藏全部「" + c + "」";
                    one.Click += delegate
                    {
                        try
                        {
                            int n = panel.HideCategory(c);
                            if (n > 0) Rebuild();
                        }
                        catch (Exception ex) { Ui.LogError(ex, "批量隐藏分类"); }
                    };
                    cm.Items.Add(one);
                }

                cm.Items.Add(new Separator());

                MenuItem unhideAll = new MenuItem();
                unhideAll.Header = "取消隐藏全部";
                unhideAll.IsEnabled = panel.HiddenCount() > 0;
                unhideAll.Click += delegate
                {
                    try
                    {
                        int n = panel.UnhideAll();
                        if (n > 0) Rebuild();
                    }
                    catch (Exception ex) { Ui.LogError(ex, "取消隐藏全部"); }
                };
                cm.Items.Add(unhideAll);

                cm.Placement = System.Windows.Controls.Primitives.PlacementMode.MousePoint;
                cm.IsOpen = true;
            }
            catch (Exception ex) { Ui.LogError(ex, "显示隐藏工具菜单"); }
        }

        // ========== 小工具 ==========

        static Button Chip(string label, bool primary, Action onClick)
        {
            Button b = new Button();
            b.Height = 28;
            b.Template = PanelWindow.MakeButtonTemplate(b.Height / 2);
            b.Padding = new Thickness(14, 0, 14, 0);
            b.Cursor = Cursors.Hand;
            b.Background = primary ? Ui.Accent : Ui.SearchBg;
            b.BorderBrush = Ui.Line;
            b.BorderThickness = new Thickness(primary ? 0 : 1);

            TextBlock t = Ui.T(label, 11.5, primary ? Brushes.White : Ui.Fg,
                primary ? FontWeights.SemiBold : FontWeights.Normal);
            t.VerticalAlignment = VerticalAlignment.Center;
            t.Margin = new Thickness(10, 0, 10, 0);
            b.Content = t;

            b.MouseEnter += delegate { b.Opacity = 0.85; };
            b.MouseLeave += delegate { b.Opacity = 1.0; };
            b.GotKeyboardFocus += delegate { b.BorderBrush = Ui.Accent; b.BorderThickness = new Thickness(2); };
            b.LostKeyboardFocus += delegate { b.BorderBrush = Ui.Line; b.BorderThickness = new Thickness(primary ? 0 : 1); };
            b.Click += delegate(object s, RoutedEventArgs e)
            {
                try
                {
                    e.Handled = true;   // 阻止冒泡到行/组标题
                    if (onClick != null) onClick();
                }
                catch (Exception ex) { Ui.LogError(ex, "隐藏项按钮"); }
            };
            return b;
        }
    }
}
