using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Text;
using System.Web.Script.Serialization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace Clover
{
    static partial class AcceptanceTest
    {

        /// <summary>
        /// 泵消息指定毫秒数，让 WPF 动画真正推进。
        ///
        /// 为什么不能用 Thread.Sleep：那只是挂起当前线程，动画时钟不前进，
        /// Completed 回调永远不会触发。DispatcherFrame 会继续处理消息队列。
        /// </summary>
        static void WaitForDispatcher(int ms)
        {
            System.Windows.Threading.DispatcherTimer t = new System.Windows.Threading.DispatcherTimer();
            t.Interval = TimeSpan.FromMilliseconds(ms);
            System.Windows.Threading.DispatcherFrame frame = new System.Windows.Threading.DispatcherFrame();
            t.Tick += delegate { t.Stop(); frame.Continue = false; };
            t.Start();
            System.Windows.Threading.Dispatcher.PushFrame(frame);
        }


        /// <summary>把真实 WPF 内容树渲染成 PNG，作为可重复检查的视觉证据。</summary>
        static void RenderVisualPng(Window window, string path)
        {
            if (window == null || string.IsNullOrEmpty(path))
                throw new ArgumentException("窗口或输出路径为空");
            FrameworkElement visual = window.Content as FrameworkElement;
            if (visual == null) throw new InvalidOperationException("窗口内容不是 FrameworkElement");
            visual.UpdateLayout();
            int width = Math.Max(1, (int)Math.Ceiling(visual.ActualWidth));
            int height = Math.Max(1, (int)Math.Ceiling(visual.ActualHeight));
            RenderTargetBitmap bitmap = new RenderTargetBitmap(
                width, height, 96, 96, PixelFormats.Pbgra32);
            bitmap.Render(visual);
            PngBitmapEncoder encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(bitmap));
            string dir = Path.GetDirectoryName(Path.GetFullPath(path));
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            using (FileStream stream = File.Create(path)) encoder.Save(stream);
        }

        /// <summary>等待生产代码报告磁贴批次已收尾，不用固定毫秒数猜机器速度。</summary>
        static bool WaitUntilDeferredRenderComplete(PanelWindow panel, int timeoutMs)
        {
            if (panel == null) return false;
            System.Reflection.FieldInfo suppress = typeof(PanelWindow).GetField("suppressDeactivate",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
            DateTime previous = (DateTime)suppress.GetValue(panel);
            try
            {
                // Rendering requires a visible panel. Unattended focus loss must not turn
                // this into an auto-hide test (covered separately); do not extend the deadline.
                suppress.SetValue(panel, DateTime.Now.AddMilliseconds(timeoutMs + 1000));
                if (!panel.IsVisible) panel.ShowPanel();
                int elapsed = 0;
                while (elapsed < timeoutMs)
                {
                    if (panel != null && panel.TestDeferredRenderComplete()) return true;
                    WaitForDispatcher(25);
                    elapsed += 25;
                }
                return panel != null && panel.TestDeferredRenderComplete();
            }
            catch { return false; }
            finally { suppress.SetValue(panel, previous); }
        }

        /// <summary>
        /// 轮询等 `navToggle` 真的可见且尺寸非零，最多等 timeoutMs。
        ///
        /// ── 为什么不用固定时长等待 ──
        ///
        /// 原来这里是 `WaitForDispatcher(400)`，假设"400ms 内布局一定完成"。
        /// 实测在基线 517252a 上 5 次里有 1 次失败。
        ///
        /// ── 真正的根因（诊断信息定位的）──
        ///
        /// 加上祖先链诊断后看到了这个：
        /// <code>
        /// Border=Visible > Grid=Visible > ... > PanelWindow=Hidden
        /// 窗口 IsVisible=False Size=912x632
        /// </code>
        /// 按钮自己完全正常（22x22、Visible），是**整个窗口被隐藏了**。
        ///
        /// 触发路径：`PanelWindow.Deactivated` → `HidePanel()`。
        /// 测试跑在无人值守环境里，窗口没有真正的用户焦点，
        /// 系统会在某个时刻派发 Deactivated（日志实测
        /// `suppress=False menu=False lbtn=False` 时无条件隐藏）。
        ///
        /// ── 所以这里做两件事 ──
        ///
        ///   1. 轮询真实条件（IsVisible + ActualWidth > 0），而不是等固定时长
        ///   2. 发现窗口被意外隐藏时调 `ShowPanel()` 恢复前置条件
        ///
        /// **这不是"重试测试"**：断言本身没被重跑，只是把"面板应当可见"
        /// 这个前置状态重新建立起来。真正的断言仍会在下面如实执行、如实失败。
        ///
        /// **没有改产品代码**：`Deactivated` 自动收起是正确行为
        /// （用户点面板外就该收起），只是无人值守环境里没有真实焦点，
        /// 它会误触发。
        /// </summary>
        static bool WaitUntilNavToggleReady(PanelWindow panel, int timeoutMs)
        {
            try
            {
                if (panel == null) return false;

                int elapsed = 0;
                while (elapsed < timeoutMs)
                {
                    Button t = panel.NavToggle;
                    if (t != null && t.IsVisible && t.ActualWidth > 0 && t.ActualHeight > 0)
                        return true;

                    // 窗口被 Deactivated 意外收起了 → 恢复前置条件
                    if (!panel.IsVisible)
                    {
                        try { panel.ShowPanel(); } catch { }
                        WaitForDispatcher(50);
                        panel.UpdateLayout();
                        elapsed += 50;
                        continue;
                    }

                    WaitForDispatcher(50);
                    panel.UpdateLayout();
                    elapsed += 50;
                }

                // 最后一轮：再确认一次
                Button last = panel.NavToggle;
                return last != null && last.IsVisible && last.ActualWidth > 0 && last.ActualHeight > 0;
            }
            catch { return false; }
        }

        /// <summary>
        /// 超时时输出诊断：按钮自身状态 + 各祖先的 Visibility + 尺寸。
        ///
        /// 为什么需要：只报"按钮不可见"没法定位是哪一层被藏了。
        /// 有了祖先链就能一眼看出是 navScroll 被收起、还是 body 没显示、
        /// 还是整个窗口没布局。
        /// </summary>
        static string DescribeNavToggle(PanelWindow panel)
        {
            try
            {
                if (panel == null) return "panel 为 null";

                Button t = panel.NavToggle;
                if (t == null) return "navToggle 为 null";

                System.Text.StringBuilder sb = new System.Text.StringBuilder();
                sb.Append("IsVisible=").Append(t.IsVisible);
                sb.Append(" Size=").Append(Math.Round(t.ActualWidth)).Append("x")
                  .Append(Math.Round(t.ActualHeight));

                // 向上走可视树，记录每一层的 Visibility
                sb.Append(" | 祖先链: ");
                DependencyObject cur = t;
                int depth = 0;
                while (cur != null && depth < 12)
                {
                    UIElement ue = cur as UIElement;
                    FrameworkElement fe = cur as FrameworkElement;
                    string name = fe != null && !string.IsNullOrEmpty(fe.Name)
                        ? fe.Name
                        : cur.GetType().Name;

                    string vis = ue != null ? ue.Visibility.ToString() : "?";
                    sb.Append(name).Append("=").Append(vis).Append(" > ");

                    cur = System.Windows.Media.VisualTreeHelper.GetParent(cur);
                    depth++;
                }
                sb.Append("(root)");

                sb.Append(" | 窗口 IsVisible=").Append(panel.IsVisible);
                sb.Append(" Size=").Append(Math.Round(panel.ActualWidth)).Append("x")
                  .Append(Math.Round(panel.ActualHeight));

                return sb.ToString();
            }
            catch (Exception ex) { return "诊断失败: " + ex.Message; }
        }

        /// <summary>递归收集标题栏窗口按钮。</summary>
        static void CollectWindowButtons(DependencyObject d, ref int count, List<string> tips)
        {
            if (d == null) return;
            try
            {
                Button b = d as Button;
                string tip = b == null ? null : b.ToolTip as string;
                if (b != null && b.Width == 32 && b.Height == 32 && IsWindowButtonTip(tip))
                {
                    count++;
                    tips.Add(tip);
                }

                int n = System.Windows.Media.VisualTreeHelper.GetChildrenCount(d);
                for (int i = 0; i < n; i++)
                    CollectWindowButtons(System.Windows.Media.VisualTreeHelper.GetChild(d, i), ref count, tips);
            }
            catch { }
        }

        /// <summary>按 tooltip 找窗口按钮。</summary>
        static Button FindWindowButtonByTip(DependencyObject d, string tip)
        {
            if (d == null) return null;
            try
            {
                Button b = d as Button;
                if (b != null && b.Width == 32 && b.Height == 32
                    && b.ToolTip is string && (string)b.ToolTip == tip)
                    return b;

                int n = System.Windows.Media.VisualTreeHelper.GetChildrenCount(d);
                for (int i = 0; i < n; i++)
                {
                    Button r = FindWindowButtonByTip(System.Windows.Media.VisualTreeHelper.GetChild(d, i), tip);
                    if (r != null) return r;
                }
            }
            catch { }
            return null;
        }

        static bool IsWindowButtonTip(string tip)
        {
            return tip == "最小化到归位"
                || tip == "最大化 / 还原" || tip == "最大化" || tip == "还原"
                || tip == "收起面板";
        }

        /// <summary>读取项目自绘对话框标题栏里的按钮可访问名称。</summary>
        static List<string> CollectDialogCaptionActions(Window dlg)
        {
            List<string> actions = new List<string>();
            try
            {
                Border outer = dlg == null ? null : dlg.Content as Border;
                Grid chrome = outer == null ? null : outer.Child as Grid;
                if (chrome != null && chrome.Children.Count > 0 && chrome.Children[0] is Grid) chrome = (Grid)chrome.Children[0];
                DependencyObject titleBar = chrome != null && chrome.Children.Count > 0
                    ? chrome.Children[0] : null;
                Wpf.Ui.Controls.TitleBar fluent = titleBar as Wpf.Ui.Controls.TitleBar;
                if (fluent != null)
                {
                    if (fluent.ShowMinimize) actions.Add("最小化窗口");
                    if (fluent.ShowMaximize) actions.Add("最大化窗口");
                    if (fluent.ShowClose) actions.Add("关闭窗口");
                    return actions;
                }
                CollectAccessibleButtonNames(titleBar, actions);
            }
            catch { }
            return actions;
        }

        static void CollectAccessibleButtonNames(DependencyObject node, List<string> names)
        {
            if (node == null) return;
            try
            {
                Button button = node as Button;
                if (button != null)
                {
                    string name = AutomationProperties.GetName(button);
                    if (!string.IsNullOrEmpty(name)) names.Add(name);
                }

                int count = VisualTreeHelper.GetChildrenCount(node);
                for (int i = 0; i < count; i++)
                    CollectAccessibleButtonNames(VisualTreeHelper.GetChild(node, i), names);
            }
            catch { }
        }

        /// <summary>把控件树里所有 TextBlock 的文字收集起来（判断"真的画出来了"）。</summary>
        static void CollectTexts(DependencyObject d, List<string> texts)
        {
            if (d == null) return;
            try
            {
                TextBlock tb = d as TextBlock;
                if (tb != null && !string.IsNullOrEmpty(tb.Text)) texts.Add(tb.Text);

                CheckBox cb = d as CheckBox;
                if (cb != null && cb.Content is string) texts.Add((string)cb.Content);

                int n = System.Windows.Media.VisualTreeHelper.GetChildrenCount(d);
                for (int i = 0; i < n; i++)
                    CollectTexts(System.Windows.Media.VisualTreeHelper.GetChild(d, i), texts);
            }
            catch { }
        }

        /// <summary>在控件树里找第一个 ScrollViewer。</summary>
        static ScrollViewer FindScrollViewer(DependencyObject d)
        {
            if (d == null) return null;
            try
            {
                ScrollViewer sv = d as ScrollViewer;
                if (sv != null) return sv;

                int n = System.Windows.Media.VisualTreeHelper.GetChildrenCount(d);
                for (int i = 0; i < n; i++)
                {
                    ScrollViewer r = FindScrollViewer(System.Windows.Media.VisualTreeHelper.GetChild(d, i));
                    if (r != null) return r;
                }
            }
            catch { }
            return null;
        }

        /// <summary>
        /// 泵消息让布局 / 滚动 / 动画真正推进。
        ///
        /// **不能用 Thread.Sleep** —— 那会阻塞 UI 线程，动画永远跑不完。
        /// </summary>
        static void Pump(int ms)
        {
            try
            {
                DispatcherFrame frame = new DispatcherFrame();
                DispatcherTimer t = new DispatcherTimer(DispatcherPriority.Background);
                t.Interval = TimeSpan.FromMilliseconds(ms);
                t.Tick += delegate { t.Stop(); frame.Continue = false; };
                t.Start();
                Dispatcher.PushFrame(frame);
            }
            catch { }
        }

        // ---------- 辅助：从测试 exe 往上找 src 目录 ----------
        static string FindSourceDir()
        {
            try
            {
                string d = AppDomain.CurrentDomain.BaseDirectory;
                for (int i = 0; i < 8 && d != null; i++)
                {
                    string candidate = Path.Combine(d, "src", "ui");
                    if (Directory.Exists(candidate)) return Path.Combine(d, "src");
                    DirectoryInfo parent = Directory.GetParent(d);
                    if (parent == null) break;
                    d = parent.FullName;
                }
            }
            catch { }
            return null;
        }

        // ---------- 辅助：递归数可视元素 ----------
        static int CountVisuals(DependencyObject d)
        {
            if (d == null) return 0;
            int n = 1;
            try
            {
                int c = VisualTreeHelper.GetChildrenCount(d);
                for (int i = 0; i < c; i++)
                    n += CountVisuals(VisualTreeHelper.GetChild(d, i));
            }
            catch { }
            return n;
        }

        /// <summary>找到顶部分类栏里的原生按钮（不含末尾“新建桌面”按钮）。</summary>
        static List<Button> FindNavItems(PanelWindow panel)
        {
            List<Button> best = new List<Button>();
            try
            {
                foreach (ScrollViewer sv in FindAll<ScrollViewer>(panel))
                {
                    WrapPanel wrap = sv.Content as WrapPanel;
                    if (wrap == null) continue;

                    List<Button> items = new List<Button>();
                    foreach (object o in wrap.Children)
                    {
                        Button b = o as Button;
                        if (b == null) continue;
                        string name = AutomationProperties.GetName(b) ?? "";
                        if (name.EndsWith("标签", StringComparison.Ordinal)) items.Add(b);
                    }
                    if (items.Count > best.Count) best = items;
                }
            }
            catch { }
            return best;
        }

        static WrapPanel FindNavWrapPanel(PanelWindow panel)
        {
            try
            {
                foreach (ScrollViewer sv in FindAll<ScrollViewer>(panel))
                {
                    WrapPanel wrap = sv.Content as WrapPanel;
                    if (wrap == null) continue;
                    foreach (object o in wrap.Children)
                    {
                        Button b = o as Button;
                        if (b != null && (AutomationProperties.GetName(b) ?? "").EndsWith("标签", StringComparison.Ordinal))
                            return wrap;
                    }
                }
            }
            catch { }
            return null;
        }

        /// <summary>数应用磁贴（TileWidthPx × TileHeightPx 的 Border）。</summary>
        static int CountTiles(PanelWindow panel)
        {
            int n = 0;
            try
            {
                double tw = PanelWindow.TileWidthPx, th = PanelWindow.TileHeightPx;
                foreach (Border b in FindAll<Border>(panel))
                {
                    if (Math.Abs(b.Width - tw) < 0.1 && Math.Abs(b.Height - th) < 0.1) n++;
                }
            }
            catch { }
            return n;
        }

        static T FindDescendant<T>(DependencyObject d) where T : DependencyObject
        {
            List<T> all = FindAll<T>(d);
            return all.Count > 0 ? all[0] : null;
        }

        /// <summary>子元素是否在视觉树上属于某个祖先（命中测试用）。</summary>
        static bool IsDescendantOfVisual(DependencyObject child, DependencyObject ancestor)
        {
            try
            {
                DependencyObject cur = child;
                while (cur != null)
                {
                    if (cur == ancestor) return true;
                    cur = VisualTreeHelper.GetParent(cur);
                }
            }
            catch { }
            return false;
        }

        static List<T> FindAll<T>(DependencyObject d) where T : DependencyObject
        {
            List<T> list = new List<T>();
            try
            {
                if (d == null) return list;
                T t = d as T;
                if (t != null) list.Add(t);
                int c = VisualTreeHelper.GetChildrenCount(d);
                for (int i = 0; i < c; i++)
                    list.AddRange(FindAll<T>(VisualTreeHelper.GetChild(d, i)));
            }
            catch { }
            return list;
        }

        // ---------- 辅助：找到用户真实的程序根目录（用于安全闸） ----------
        static string FindRealBaseDir()
        {
            try
            {
                string exeDir = AppDomain.CurrentDomain.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar);
                // 测试 exe 在 tests\bin 下，真实程序在 clover-start 下
                // 这里只做"拒绝保护"用，取不到就返回 null（不阻断）
                DirectoryInfo di = new DirectoryInfo(exeDir);
                for (int i = 0; i < 6 && di != null; i++)
                {
                    if (di.Name.Equals("clover-start", StringComparison.OrdinalIgnoreCase))
                        return di.FullName;
                    di = di.Parent;
                }
            }
            catch { }
            return null;
        }

        static void WriteManualApps(string root, string[][] rows)
        {
            List<object> arr = new List<object>();
            foreach (string[] r in rows)
            {
                Dictionary<string, object> m = new Dictionary<string, object>();
                m["name"] = r[0];
                m["path"] = r[1];
                m["category"] = r[2];
                arr.Add(m);
            }
            Dictionary<string, object> d = new Dictionary<string, object>();
            d["apps"] = arr;
            JavaScriptSerializer ser = new JavaScriptSerializer();
            File.WriteAllText(Path.Combine(root, "config", "manual-apps.json"),
                ser.Serialize(d), new UTF8Encoding(false));
        }

        /// <summary>往 manual-apps.json 追加一批条目（用于造出可滚动的内容）。</summary>
        static void AppendManualApps(string root, List<object> extra)
        {
            string p = Path.Combine(root, "config", "manual-apps.json");
            JavaScriptSerializer ser = new JavaScriptSerializer();
            List<object> arr = new List<object>();

            if (File.Exists(p))
            {
                try
                {
                    Dictionary<string, object> old =
                        ser.Deserialize<Dictionary<string, object>>(File.ReadAllText(p, Encoding.UTF8));
                    object o;
                    if (old != null && old.TryGetValue("apps", out o) && o != null)
                    {
                        foreach (object x in (System.Collections.IEnumerable)o) arr.Add(x);
                    }
                }
                catch { }
            }

            arr.AddRange(extra);
            Dictionary<string, object> d = new Dictionary<string, object>();
            d["apps"] = arr;
            File.WriteAllText(p, ser.Serialize(d), new UTF8Encoding(false));
        }

        static string Argument(string[] args, string name)
        {
            if (args == null) return null;
            for (int i = 0; i < args.Length - 1; i++)
            {
                if (string.Equals(args[i], name, StringComparison.OrdinalIgnoreCase))
                    return args[i + 1];
            }
            return null;
        }

        static void WriteReport(string reportPath, string dataDir)
        {
            if (string.IsNullOrEmpty(reportPath)) return;
            try
            {
                Dictionary<string, object> d = new Dictionary<string, object>();
                d["suite"] = "AcceptanceTest";
                d["time"] = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");
                d["passed"] = passed;
                d["failed"] = failed;
                d["ok"] = failed == 0;
                d["dataDir"] = dataDir;
                d["note"] = "运行在临时目录，未接触用户真实 config";

                List<object> items = new List<object>();
                foreach (object o in evidence)
                {
                    Item it = o as Item;
                    if (it == null) continue;
                    Dictionary<string, object> e = new Dictionary<string, object>();
                    e["name"] = it.name;
                    e["ok"] = it.ok;
                    e["detail"] = it.detail;
                    items.Add(e);
                }
                d["evidence"] = items;

                JavaScriptSerializer ser = new JavaScriptSerializer();
                string json = ser.Serialize(d);

                string dir = Path.GetDirectoryName(Path.GetFullPath(reportPath));
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                File.WriteAllText(reportPath, json, new UTF8Encoding(false));
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine("写证据报告失败: " + ex.Message);
            }
        }
    }
}
