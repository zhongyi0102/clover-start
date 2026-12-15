using System;
using System.Collections.Generic;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace Clover
{
    /// <summary>
    /// 虚拟桌面的图标视图：大图标 + 名称、**自由摆放**、框选、多选。
    ///
    /// ── 为什么用 Canvas 而不是 WrapPanel ──
    ///
    /// 桌面图标的本质是「每个图标有独立坐标」，WrapPanel 会自动排列，
    /// 和「拖到哪停在哪」根本冲突。Canvas 天然支持绝对定位。
    ///
    /// ── 坐标存哪 ──
    ///
    /// `VirtualDesks` 里按「文件名 → (x,y)」。本控件只管画和改，
    /// 写盘由调用方（PanelWindow）在拖动结束/整理后统一 Save。
    ///
    /// ── 交互 ──
    ///
    ///   · 拖动图标   自由移动，松手写坐标
    ///   · 框选       空白处按下拖动出选框
    ///   · Ctrl 点选  切换单项
    ///   · Shift 连选 按列表顺序范围选择
    ///   · Ctrl+A     全选当前可见项
    ///   · 双击       打开
    ///   · 右键       空白 / 图标 两套菜单
    ///
    /// ── 已知边界 ──
    ///
    /// 面板内部拖动只改布局；离开窗口才交给系统拖放。
    /// Ctrl+Z 只撤销摆放，不撤销系统或跨目录文件移动。
    /// </summary>
    partial class DesktopView
    {
        void OnKey(object s, KeyEventArgs e)
        {
            if (HandleKey(Ui.EffectiveKey(e), Keyboard.Modifiers)) e.Handled = true;
        }

        internal bool HandleKey(Key key, ModifierKeys modifiers)
        {
            try
            {
                if (key == Key.F5 && !deletePending && (owner == null || !owner.DeskTransferPending)) { Load(deskName); return true; }
                if (TransferPending) return true;
                bool ctrl = (modifiers & ModifierKeys.Control) != 0;

                if (Ui.IsContextMenuKey(key, modifiers))
                {
                    if (IsVisibleItem(currentItem) && currentItem.IsSelected)
                    { ShowItemMenu(currentItem, true); return true; }
                    foreach (Item item in items)
                        if (item.IsSelected && item.Host.Visibility == Visibility.Visible)
                        { ShowItemMenu(item, true); return true; }
                    ShowBlankMenu(true);
                    return true;
                }

                if (ctrl && key == Key.A)
                {
                    SelectAllVisible();
                    return true;
                }
                if (ctrl && key == Key.Z)
                {
                    UndoLayout();
                    return true;
                }
                if (key == Key.Left || key == Key.Right || key == Key.Up || key == Key.Down)
                {
                    SelectNearest(key, (modifiers & ModifierKeys.Shift) != 0);
                    return true;
                }
                if (key == Key.Delete) { DeleteSelected(); return true; }
                if (key == Key.F2)
                {
                    foreach (Item item in items)
                        if (item.IsSelected && item.Host.Visibility == Visibility.Visible) { RenameItem(item); break; }
                    return true;
                }

                if (key == Key.Escape)
                {
                    if (dragging)
                    {
                        ClearDragPreview();
                        ResetDragState();
                        canvas.ReleaseMouseCapture();
                        return true;
                    }
                    if (bandSelecting) { bandSelecting = false; HideBand(); canvas.ReleaseMouseCapture(); return true; }
                    if (SelectedPaths().Count == 0) return false;
                    ClearSelection();
                    return true;
                }
                if (key == Key.Enter)
                {
                    if (IsVisibleItem(currentItem) && currentItem.IsSelected) { OpenItem(currentItem); return true; }
                    foreach (Item item in items)
                        if (item.IsSelected && item.Host.Visibility == Visibility.Visible) { OpenItem(item); return true; }
                }
            }
            catch { }
            return false;
        }

        void SelectNearest(Key direction, bool extend)
        {
            Item anchor = IsVisibleItem(currentItem) ? currentItem : null, next = null;
            if (anchor == null)
                foreach (Item item in items)
                    if (item.IsSelected && item.Host.Visibility == Visibility.Visible) { anchor = item; break; }
            double best = double.MaxValue;
            foreach (Item item in items)
            {
                if (item.Host.Visibility != Visibility.Visible || ReferenceEquals(item, anchor)) continue;
                if (anchor == null) { next = item; break; }
                double dx = item.X - anchor.X, dy = item.Y - anchor.Y;
                if ((direction == Key.Left && dx >= 0) || (direction == Key.Right && dx <= 0)
                    || (direction == Key.Up && dy >= 0) || (direction == Key.Down && dy <= 0)) continue;
                double primary = direction == Key.Left || direction == Key.Right ? Math.Abs(dx) : Math.Abs(dy);
                double cross = direction == Key.Left || direction == Key.Right ? Math.Abs(dy) : Math.Abs(dx);
                double score = primary + cross * 3;
                if (score < best) { best = score; next = item; }
            }
            if (next == null) return;
            if (extend)
            {
                if (!IsVisibleItem(rangeAnchor)) rangeAnchor = anchor ?? next;
                if (keyboardRange.Count == 0 || !ReferenceEquals(keyboardRange[keyboardRange.Count - 1], anchor))
                {
                    keyboardRange.Clear();
                    if (anchor != null) keyboardRange.Add(anchor);
                }
                int previous = keyboardRange.IndexOf(next);
                if (previous >= 0) keyboardRange.RemoveRange(previous + 1, keyboardRange.Count - previous - 1);
                else keyboardRange.Add(next);
                foreach (Item item in items) SetSelected(item, keyboardRange.Contains(item));
                currentItem = next;
            }
            else SelectOnly(next);
            next.Host.BringIntoView();
        }

        // ========== 命中与选择 ==========

        Item HitItem(Point p)
        {
            try
            {
                // 倒序：后加的在上层
                for (int i = items.Count - 1; i >= 0; i--)
                {
                    Item it = items[i];
                    if (it.Host.Visibility != Visibility.Visible) continue;
                    if (p.X >= it.X && p.X <= it.X + CellW &&
                        p.Y >= it.Y && p.Y <= it.Y + CellH)
                        return it;
                }
            }
            catch { }
            return null;
        }

        void ClearSelection()
        {
            keyboardRange.Clear();
            InvalidateItemMenu();
            currentItem = rangeAnchor = null;
            foreach (Item it in items) SetSelected(it, false);
        }

        /// <summary>供桌面收纳页面外围空白复用，与画布内空白点击保持同一语义。</summary>
        internal void ClearSelectionFromBackground()
        {
            if (selected.Count == 0 && currentItem == null && rangeAnchor == null) return;
            ClearSelection();
        }

        void SelectOnly(Item one)
        {
            keyboardRange.Clear();
            foreach (Item it in items) SetSelected(it, ReferenceEquals(it, one));
            currentItem = rangeAnchor = one;
        }

        void ToggleSelect(Item one)
        {
            keyboardRange.Clear();
            SetSelected(one, !one.IsSelected);
            currentItem = one;
            rangeAnchor = one;
        }

        void SelectRange(Item to)
        {
            keyboardRange.Clear();
            try
            {
                int a = IsVisibleItem(rangeAnchor) ? items.IndexOf(rangeAnchor)
                    : items.FindIndex(delegate(Item x) { return x.IsSelected; });
                int b = items.IndexOf(to);
                if (a < 0 || b < 0) { SelectOnly(to); return; }

                int lo = Math.Min(a, b), hi = Math.Max(a, b);
                for (int i = 0; i < items.Count; i++)
                    SetSelected(items[i], i >= lo && i <= hi && items[i].Host.Visibility == Visibility.Visible);
                rangeAnchor = items[a];
                currentItem = to;
            }
            catch { SelectOnly(to); }
        }

        void SetSelected(Item it, bool on)
        {
            try
            {
                if (it == null) return;

                if (it.IsSelected == on) return;
                InvalidateItemMenu();
                it.IsSelected = on;
                if (on) selected.Add(it.Name);
                else selected.Remove(it.Name);

                if (it.Host != null)
                {
                    it.Host.Background = on ? Ui.AccentSoft : Brushes.Transparent;
                    it.Host.BorderBrush = on ? Ui.Accent : Brushes.Transparent;
                }
                if (OnSelectionChanged != null) OnSelectionChanged();
            }
            catch { }
        }

        // ========== 框选 ==========

        void ShowBand(Point a, Point b)
        {
            try
            {
                if (overlay == null) return;

                if (bandRect == null)
                {
                    bandRect = new System.Windows.Shapes.Rectangle();
                    bandRect.Fill = new SolidColorBrush(Color.FromArgb(40, 56, 140, 72));
                    bandRect.Stroke = Ui.Accent;
                    bandRect.StrokeThickness = 1;
                    bandRect.StrokeDashArray = new DoubleCollection(new double[] { 3, 2 });
                    bandRect.IsHitTestVisible = false;
                    overlay.Children.Add(bandRect);
                }

                double x = Math.Min(a.X, b.X);
                double y = Math.Min(a.Y, b.Y);
                double w = Math.Abs(b.X - a.X);
                double h = Math.Abs(b.Y - a.Y);

                Canvas.SetLeft(bandRect, x);
                Canvas.SetTop(bandRect, y);
                bandRect.Width = Math.Max(1, w);
                bandRect.Height = Math.Max(1, h);
                bandRect.Visibility = Visibility.Visible;
            }
            catch { }
        }

        void HideBand()
        {
            try
            {
                if (bandRect != null) bandRect.Visibility = Visibility.Collapsed;
            }
            catch { }
        }

        void ApplyBandSelection(Point a, Point b)
        {
            try
            {
                double x1 = Math.Min(a.X, b.X), x2 = Math.Max(a.X, b.X);
                double y1 = Math.Min(a.Y, b.Y), y2 = Math.Max(a.Y, b.Y);

                bool ctrl = (Keyboard.Modifiers & ModifierKeys.Control) != 0;

                foreach (Item it in items)
                {
                    bool hit = !(it.X + CellW < x1 || it.X > x2 ||
                                 it.Y + CellH < y1 || it.Y > y2);
                    if (it.Host.Visibility != Visibility.Visible) { SetSelected(it, false); continue; }
                    if (hit) SetSelected(it, true);
                    else if (!ctrl) SetSelected(it, false);
                }
                if (currentItem == null || !currentItem.IsSelected)
                    currentItem = items.Find(item => item.IsSelected);
                rangeAnchor = currentItem;
            }
            catch { }
        }

        // ========== 菜单 ==========

    }
}
