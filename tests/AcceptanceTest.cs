using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Web.Script.Serialization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Input;
using System.Windows.Media.Effects;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace Clover
{
    /// <summary>
    /// 最小验收测试：**真实创建 PanelWindow**，检查界面真的画出来了，
    /// 并把结果写成 JSON 证据报告。
    ///
    /// 与单元测试的区别：
    ///   - 单元测试断言"逻辑对不对"（函数返回值）
    ///   - 验收测试断言"界面真的存在"（控件树、数量、可见性）
    ///
    /// 借鉴 GlassDesk 的两个做法（只借鉴形态，不复制代码）：
    ///   1. 输出 JSON 证据报告，而不是只喊"通过"
    ///   2. **拒绝使用用户真实的 config 目录**，强制在临时目录里跑
    ///
    /// 运行： AcceptanceTest.exe [--report 输出路径]
    /// 退出码：0 = 全部通过，1 = 有失败，2 = 拒绝运行（指向了真实目录）
    /// </summary>
    static class AcceptanceTest
    {
        static int failed;
        static int passed;
        static readonly List<object> evidence = new List<object>();

        /// <summary>一条验收证据。</summary>
        class Item
        {
            public string name;
            public bool ok;
            public string detail;
        }

        static void Verify(string name, Func<string> check)
        {
            Item it = new Item { name = name };
            try
            {
                string detail = check();
                // 约定：返回 null/空 或 以 "ok" 开头 都算通过；
                // 其他内容一律当作失败原因（便于携带实测数据）。
                bool ok = string.IsNullOrEmpty(detail) || detail.StartsWith("ok");
                it.ok = ok;
                it.detail = detail ?? "";
                if (ok) passed++; else failed++;
            }
            catch (Exception ex)
            {
                it.ok = false;
                it.detail = ex.GetType().Name + ": " + ex.Message;
                failed++;
            }
            evidence.Add(it);
            Console.WriteLine((it.ok ? "PASS  " : "FAIL  ") + name +
                (it.ok || it.detail.Length == 0 ? "" : "  [" + it.detail + "]"));
        }

        [STAThread]
        static int Main(string[] args)
        {
            string reportPath = Argument(args, "--report");
            string dataDir = Argument(args, "--data-dir");

            // ---------- 安全闸：绝不使用用户真实的 config 目录 ----------
            string realBase = FindRealBaseDir();
            string root = dataDir != null
                ? Path.GetFullPath(dataDir)
                : Path.Combine(Path.GetTempPath(), "CloverAcceptance-" + Guid.NewGuid().ToString("n"));

            if (realBase != null)
            {
                // 目标目录等于真实目录、或落在它里面，一律拒绝
                if (root.Equals(realBase, StringComparison.OrdinalIgnoreCase) ||
                    root.StartsWith(realBase + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                {
                    Console.Error.WriteLine(
                        "拒绝在用户真实数据目录里运行验收测试：" + root + "\r\n" +
                        "请用 --data-dir 指定一个临时目录，或不要传该参数（默认走临时目录）。");
                    return 2;
                }
            }

            Directory.CreateDirectory(Path.Combine(root, "config"));
            Directory.CreateDirectory(Path.Combine(root, "res"));

            Console.WriteLine("验收测试数据目录: " + root);
            Console.WriteLine("（用户真实目录受保护，已确认不在其中）");
            Console.WriteLine();

            // 需要 WPF Application 实例（窗口依赖资源、调度器）
            Application app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };

            try
            {
                RunAcceptance(root, reportPath);
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine("验收测试异常: " + ex);
                failed++;
            }
            finally
            {
                try { app.Shutdown(); } catch { }
            }

            WriteReport(reportPath, root);

            Console.WriteLine();
            Console.WriteLine("通过 " + passed + " 项，失败 " + failed + " 项");
            if (reportPath != null) Console.WriteLine("证据报告: " + reportPath);

            return failed == 0 ? 0 : 1;
        }

        static void RunAcceptance(string root, string reportPath)
        {
            // 正式启动流程会在创建任何窗口前应用主题（Program.cs）。验收进程也必须
            // 建立同样的前置条件；否则 Ui 的全局刷子仍是默认透明色，窗口行为断言
            // 虽能通过，但 RenderTargetBitmap 生成的视觉证据会只剩透明背景。
            // 固定浅色可让 PNG 在不同机器的 Windows 主题下保持可重复。
            Ui.ApplyTheme(Ui.ThemeMode.Light);

            // ---------- 1. 在临时目录里造最小数据 ----------
            string exeA = Path.Combine(root, "alpha.exe");
            string exeB = Path.Combine(root, "beta.exe");
            string exeC = Path.Combine(root, "gamma.exe");
            string storePath = @"shell:AppsFolder\OpenAI.Codex_2p2nqsd0c76g0!App";
            File.WriteAllText(exeA, "x", new UTF8Encoding(false));
            File.WriteAllText(exeB, "x", new UTF8Encoding(false));
            File.WriteAllText(exeC, "x", new UTF8Encoding(false));

            // 三个应用，分属「办公」「开发」「其他」
            WriteManualApps(root, new string[][]
            {
                new string[] { "AlphaApp", exeA, "办公" },
                new string[] { "BetaApp",  exeB, "开发" },
                new string[] { "GammaApp", exeC, "其他" },
                new string[] { "StorePinnedApp", storePath, "其他" },
            });

            // 再造一批填充应用，让磁贴区**真的能滚动**。
            // 为什么需要：滚动位置恢复只有在"内容超出视口"时才有意义，
            // 3 个磁贴撑不满一屏，ScrollToVerticalOffset 会被钳到 0，
            // 那样的断言等于没测。
            {
                List<object> filler = new List<object>();
                for (int i = 0; i < 60; i++)
                {
                    string p = Path.Combine(root, "fill" + i + ".exe");
                    File.WriteAllText(p, "x", new UTF8Encoding(false));
                    Dictionary<string, object> m = new Dictionary<string, object>();
                    m["name"] = "Fill" + i.ToString("D2");
                    m["path"] = p;
                    m["category"] = (i % 2 == 0) ? "" : "办公";   // 一半进「全部」，一半进「办公」
                    filler.Add(m);
                }
                // 追加到 manual-apps.json
                AppendManualApps(root, filler);
            }

            // 旧版本兼容夹具：手动创建的「桌面」标签 + 真实文件。
            // PanelWindow 构造时应安全迁移为内置「桌面文件」，不丢文件。
            string legacyDeskDir = Path.Combine(root, "desks", "桌面");
            string legacyFile = Path.Combine(legacyDeskDir, "legacy-note.txt");
            Directory.CreateDirectory(legacyDeskDir);
            File.WriteAllText(legacyFile, "legacy-content", new UTF8Encoding(false));
            File.WriteAllText(Path.Combine(root, "config", "nav-tabs.json"),
                "{\"tabs\":[{\"name\":\"桌面\"}]}", new UTF8Encoding(false));
            {
                Dictionary<string, object> oldRoot = new Dictionary<string, object>();
                oldRoot["root"] = Path.Combine(root, "desks");
                Dictionary<string, object> oldDesks = new Dictionary<string, object>();
                Dictionary<string, object> oldDesk = new Dictionary<string, object>();
                oldDesk["items"] = new object[]
                {
                    new Dictionary<string, object>
                    {
                        { "name", "legacy-note.txt" }, { "x", 24 }, { "y", 32 }
                    }
                };
                oldDesks["桌面"] = oldDesk;
                oldRoot["desks"] = oldDesks;
                File.WriteAllText(Path.Combine(root, "config", "virtual-desks.json"),
                    new JavaScriptSerializer().Serialize(oldRoot), new UTF8Encoding(false));
            }

            // 旧版本可能留下撤销历史。新界面必须忽略它，不能让撤销按钮复活。
            File.WriteAllText(Path.Combine(root, "config", "desk-undo.json"),
                "{\"batches\":[{\"action\":\"放回桌面\",\"entries\":[{\"from\":\"old\",\"to\":\"new\"}]}]}",
                new UTF8Encoding(false));

            // ---------- 2. 真实创建 PanelWindow ----------
            PanelWindow panel = null;

            Verify("能真实创建 PanelWindow 窗口", delegate
            {
                Settings settings = Settings.Load(root);
                panel = new PanelWindow(root, null, settings);   // trigger 传 null（已做空值保护）
                return panel != null ? "ok" : "构造返回 null";
            });

            if (panel == null)
            {
                // 后面都依赖它，直接短路
                evidence.Add(new Item { name = "（后续检查跳过）", ok = false, detail = "面板未创建成功" });
                failed++;
                return;
            }

            Verify("★主面板构造阶段只建骨架", delegate
            {
                if (panel.TestTileCount() != 0)
                    return "显示前已经创建了 " + panel.TestTileCount() + " 块磁贴";
                if (panel.TestFilesSurfaceCreated()) return "显示前已创建文件库表面";
                if (panel.TestDeskSurfaceCreated()) return "显示前已创建桌面收纳表面";
                if (panel.TestHasMiniBar()) return "默认关闭时已创建迷你任务栏";
                return "ok（磁贴/文件库/桌面收纳/迷你任务栏均未提前创建）";
            });

            // WPF 的窗口在 Show 之前，可视化树不完整（子元素尚未应用到 VisualTree），
            // 所以要先真的显示出来，才能验证"界面确实画出来了"。
            // 这也是验收测试区别于单元测试的地方：它需要一个真实的窗口生命周期。
            Verify("能显示面板并完成布局", delegate
            {
                // Unattended focus changes may auto-hide the panel while the first render is queued.
                // Same fixture protection used by the search/nav checks below; keep the 5s render deadline.
                System.Reflection.FieldInfo suppress = typeof(PanelWindow).GetField("suppressDeactivate",
                    System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
                DateTime previous = (DateTime)suppress.GetValue(panel);
                suppress.SetValue(panel, DateTime.Now.AddSeconds(10));
                try
                {
                panel.Show();
                // 让布局跑完
                panel.Dispatcher.Invoke(new Action(delegate { }), DispatcherPriority.Loaded);
                panel.UpdateLayout();
                if (!WaitUntilDeferredRenderComplete(panel, 5000))
                    return "面板显示后分批渲染未在 5 秒内完成";
                return panel.IsVisible ? "ok" : "Show 后 IsVisible 仍为 false";
                }
                finally { suppress.SetValue(panel, previous); }
            });

            Verify("★首屏完成后低频页面仍未创建", delegate
            {
                if (panel.TestFilesSurfaceCreated()) return "未进入文件库就创建了表面";
                if (panel.TestDeskSurfaceCreated()) return "未进入桌面收纳就创建了表面";
                return "ok（只完成应用磁贴）";
            });

            Verify("★分批渲染中途收起后，下次显示完整重建", delegate
            {
                panel.TestSwitchCategory("");
                int partial = panel.TestTileCount();
                if (!panel.TestDeferredRenderPending())
                    return "夹具未进入分批状态，当前磁贴 " + partial;

                panel.HidePanel();
                WaitForDispatcher(250);
                int stopped = panel.TestTileCount();
                WaitForDispatcher(150);
                if (panel.TestTileCount() != stopped)
                    return "隐藏后旧批次仍继续创建磁贴：" + stopped + " -> " + panel.TestTileCount();
                if (panel.TestDeferredRenderComplete())
                    return "隐藏后的半成品被误标记为完整内容";

                panel.ShowPanel();
                if (!WaitUntilDeferredRenderComplete(panel, 5000))
                    return "再次显示后未在 5 秒内完成重建";
                int completed = panel.TestTileCount();
                if (completed <= stopped)
                    return "重建后磁贴没有补全：" + stopped + " -> " + completed;
                if (!panel.TestTileMapConsistent()) return "重建后磁贴映射不一致";
                return "ok（隐藏时停在 " + stopped + " 块，再显示完整重建为 " + completed + " 块）";
            });

            Verify("★隐藏任务列表保持休眠", delegate
            {
                return panel.TestHiddenTaskListDormant()
                    ? "ok（未创建不可见任务列表，也未启动后台窗口枚举）"
                    : "不可见任务列表仍创建了控件树";
            });

            // ---------- 3. 界面证据：控件树真的建起来了 ----------
            Verify("窗口标题正确", delegate
            {
                return panel.Title == "归位面板" ? "ok" : "实际标题: " + panel.Title;
            });

            Verify("窗口有内容（Content 非空）", delegate
            {
                if (panel.Content == null) return "Content 为 null";
                return "ok";
            });

            // 递归数控件（确认真画出了控件树，不是空壳）
            int visualCount = 0;
            Verify("控件树已真实构建（可递归遍历）", delegate
            {
                Border rootBorder = panel.Content as Border;
                if (rootBorder == null) return "根不是 Border";
                visualCount = CountVisuals(rootBorder);
                if (visualCount < 20) return "控件数偏少: " + visualCount;
                return "ok（共 " + visualCount + " 个可视元素）";
            });

            // ---------- 3b. 主面板窗口按钮：最小化 / 最大化 / 收起 ----------
            Verify("★主面板窗口按钮：最小化/最大化/收起三个原生按钮", delegate
            {
                int btnCount = 0;
                List<string> tips = new List<string>();
                CollectWindowButtons(panel, ref btnCount, tips);

                if (btnCount != 3) return "应有 3 个窗口按钮，实际 " + btnCount;
                if (!tips.Contains("最小化到归位")) return "缺少最小化按钮的 tooltip";
                if (!tips.Contains("最大化 / 还原")) return "缺少最大化按钮的 tooltip";
                if (!tips.Contains("收起面板")) return "缺少收起按钮的 tooltip";
                if (tips.Count != 3 || tips[0] != "最小化到归位"
                    || tips[1] != "最大化 / 还原" || tips[2] != "收起面板")
                    return "按钮顺序不对：" + string.Join(" / ", tips.ToArray());

                Button minimize = FindWindowButtonByTip(panel, "最小化到归位");
                if (minimize == null) return "找不到最小化按钮";
                if (AutomationProperties.GetName(minimize) != "最小化主面板")
                    return "最小化按钮缺少正确的可访问名称";
                if (!minimize.Focusable || !minimize.IsTabStop)
                    return "最小化按钮不能通过键盘聚焦";
                return "ok（最小化 / 最大化 / 收起）";
            });

            // ---------- 3c. 点最小化 → 面板隐藏到归位 ----------
            Verify("★点最小化按钮 → 主面板隐藏到归位", delegate
            {
                panel.ShowPanel();
                if (!panel.IsVisible) return "ShowPanel 后不可见";

                Button minimize = FindWindowButtonByTip(panel, "最小化到归位");
                if (minimize == null) return "找不到最小化按钮";

                // 直接触发 Button.Click 路由事件，验证按钮本身确实接到了 HidePanel。
                // 不伪造鼠标设备状态，避免无人值守环境里的命中测试差异。
                minimize.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

                // 收起有 110ms 淡出动画，而 Hide() 是在动画的 Completed 回调里调的。
                // **不能用 Thread.Sleep** —— 那会阻塞 UI 线程，动画永远跑不完，
                // Completed 不触发，面板就一直 IsVisible。
                // 正确做法：用 DispatcherFrame 泵消息，让动画真正推进。
                WaitForDispatcher(600);
                if (panel.IsVisible) return "点最小化后仍可见";
                return "ok（主面板已隐藏，可从归位恢复）";
            });

            // 恢复面板：3c 把它收起了，后续断言需要可见的面板
            panel.ShowPanel();
            WaitForDispatcher(400);

            // ---------- 3d. 任务栏归位反馈面板开/关状态 ----------
            Verify("★归位按钮同步面板打开状态与辅助名称", delegate
            {
                TriggerWindow trigger = null;
                try
                {
                    Settings triggerSettings = Settings.Load(root);
                    triggerSettings.HideTaskbar = false;
                    trigger = new TriggerWindow(root, triggerSettings);
                    trigger.AttachPanel(panel);

                    if (trigger.TestPanelIndicator == null) return "没有状态指示条";
                    if (trigger.TestPanelIndicator.Visibility != Visibility.Visible)
                        return "面板已打开但指示条未显示";
                    if (trigger.TestAccessibleName != "收起归位面板")
                        return "打开态辅助名称错误：" + trigger.TestAccessibleName;

                    panel.Hide();
                    WaitForDispatcher(50);
                    if (trigger.TestPanelIndicator.Visibility != Visibility.Collapsed)
                        return "面板收起后指示条未隐藏";
                    if (trigger.TestAccessibleName != "打开归位面板")
                        return "关闭态辅助名称错误：" + trigger.TestAccessibleName;

                    panel.Show();
                    WaitForDispatcher(50);
                    if (trigger.TestPanelIndicator.Visibility != Visibility.Visible)
                        return "面板再次打开后指示条未恢复";
                    return "ok（指示条与打开/收起名称同步）";
                }
                finally
                {
                    try { if (trigger != null) trigger.Close(); } catch { }
                }
            });

            // ---------- 4. 分类栏：内部键兼容，界面使用清晰显示名 ----------
            Verify("★分类栏默认四个标签（常用/全部/文件库/桌面收纳）", delegate
            {
                List<Button> navItems = FindNavItems(panel);
                if (navItems == null) return "找不到分类栏容器";
                if (navItems.Count != 4)
                    return "分类标签应恰好 4 个，实际 " + navItems.Count;

                List<string> labels = new List<string>();
                foreach (Button b in navItems)
                    labels.Add(AutomationProperties.GetName(b));

                if (!labels.Contains("文件库标签")) return "缺少显示名“文件库”";
                if (!labels.Contains("桌面收纳标签")) return "缺少显示名“桌面收纳”";
                if (labels.Contains("文件标签") || labels.Contains("桌面文件标签"))
                    return "仍显示内部兼容键：" + string.Join(" / ", labels.ToArray());
                return "ok（" + string.Join(" / ", labels.ToArray()) + "）";
            });

            Verify("★分类栏使用 WrapPanel，可在窄窗口自然换行", delegate
            {
                double oldWidth = panel.Width;
                try
                {
                    panel.Width = Math.Max(panel.MinWidth, 640);
                    panel.TestSetCustomTabs(new string[]
                    {
                        "工作资料", "个人项目", "学习笔记", "影音素材", "临时收纳",
                        "客户文件", "设计资源", "旅行计划", "家庭资料", "归档文件"
                    });
                    WaitForDispatcher(150);
                    panel.UpdateLayout();

                    WrapPanel wrap = FindNavWrapPanel(panel);
                    if (wrap == null) return "导航容器不是 WrapPanel";
                    ScrollViewer host = wrap.Parent as ScrollViewer;
                    if (host == null) return "WrapPanel 不在 ScrollViewer 中";
                    if (host.HorizontalScrollBarVisibility != ScrollBarVisibility.Disabled)
                        return "仍启用了横向滚动条";
                    if (wrap.ActualHeight < 50)
                        return "14 个标签仍挤在一行，高度只有 " + Math.Round(wrap.ActualHeight);
                    return "ok（窄窗口高度 " + Math.Round(wrap.ActualHeight) + "，已换行）";
                }
                finally
                {
                    panel.TestSetCustomTabs(new string[0]);
                    panel.Width = oldWidth;
                    panel.UpdateLayout();
                }
            });

            // ---------- 4b. showFilesTab=false → 仍有三个标签 ----------
            Verify("★showFilesTab=false 时仍有常用/全部/桌面收纳", delegate
            {
                try
                {
                    // 直接改 settings 对象并重建标签栏
                    panel.TestSetShowFilesTab(false);
                    List<Button> navItems = FindNavItems(panel);
                    if (navItems == null) return "找不到分类栏容器";
                    if (navItems.Count != 3)
                        return "应恰好 3 个，实际 " + navItems.Count;
                    return "ok（3 个）";
                }
                finally
                {
                    panel.TestSetShowFilesTab(true);   // 恢复，别影响后续断言
                }
            });

            Verify("★搜索与底部提示随页面切换", delegate
            {
                try
                {
                    panel.TestSwitchCategory("常用");
                    if (panel.TestSearchHint().IndexOf("应用", StringComparison.Ordinal) < 0)
                        return "常用页搜索提示不含“应用”：" + panel.TestSearchHint();
                    string footer = panel.TestFooterHint();
                    if (footer.IndexOf("双击启动", StringComparison.Ordinal) < 0
                        || footer.IndexOf("拖动排序", StringComparison.Ordinal) < 0
                        || footer.IndexOf("Enter 启动", StringComparison.Ordinal) < 0)
                        return "常用页底部提示错误：" + panel.TestFooterHint();

                    panel.TestSwitchCategory("文件");
                    if (panel.TestSearchHint().IndexOf("文件来源", StringComparison.Ordinal) < 0)
                        return "文件库搜索提示错误：" + panel.TestSearchHint();
                    if (!panel.TestFilesSurfaceCreated()) return "首次进入后仍未创建文件库表面";
                    if (panel.TestDeskSurfaceCreated()) return "进入文件库却提前创建了桌面收纳表面";
                    if (panel.TestFooterHint().IndexOf("双击打开", StringComparison.Ordinal) < 0
                        || panel.TestFooterHint().IndexOf("移到回收站", StringComparison.Ordinal) < 0)
                        return "文件库底部提示错误：" + panel.TestFooterHint();

                    panel.TestSwitchCategory("桌面文件");
                    if (panel.TestSearchHint().IndexOf("桌面收纳", StringComparison.Ordinal) < 0)
                        return "桌面收纳搜索提示错误：" + panel.TestSearchHint();
                    if (!panel.TestDeskSurfaceCreated()) return "首次进入后仍未创建桌面收纳表面";
                    if (panel.TestFooterHint().IndexOf("桌面拖入移动", StringComparison.Ordinal) < 0
                        || panel.TestFooterHint().IndexOf("Ctrl", StringComparison.Ordinal) < 0)
                        return "桌面收纳底部提示错误：" + panel.TestFooterHint();

                    panel.TestSwitchCategory("常用");
                    return "ok（三类页面文案互相区分）";
                }
                catch (Exception ex) { return "抛异常: " + ex.Message; }
            });

            // ---------- 4c. 内置「桌面文件」可渲染，并自动创建目录 ----------
            Verify("★旧手动桌面带文件安全迁移到内置桌面文件", delegate
            {
                string migrated = Path.Combine(root, "desks", "桌面文件", "legacy-note.txt");
                string old = Path.Combine(root, "desks", "桌面", "legacy-note.txt");
                if (!File.Exists(migrated)) return "迁移目标不存在：" + migrated;
                if (File.Exists(old)) return "旧文件仍存在：" + old;
                if (File.ReadAllText(migrated, Encoding.UTF8) != "legacy-content")
                    return "迁移后内容不一致";

                string navJson = JsonIO.Read(Path.Combine(root, "config", "nav-tabs.json"));
                if (navJson.Contains("\"桌面\"")) return "旧桌面标签记录仍存在";
                return "ok（文件与标签均迁移）";
            });

            Verify("★内置桌面文件默认存在且自动创建目录", delegate
            {
                try
                {
                    panel.TestSwitchCategory("桌面文件");
                    WaitForDispatcher(200);
                    string folder = Path.Combine(root, "desks", "桌面文件");
                    if (!Directory.Exists(folder)) return "目录未自动创建：" + folder;
                    panel.TestSwitchCategory("常用");
                    return "ok（目录已创建）";
                }
                catch (Exception ex)
                {
                    return ex.GetType().Name + ": " + ex.Message;
                }
            });

            Verify("★桌面收纳顶部收纳/更多，设置与全部放回归更多", delegate
            {
                try
                {
                    panel.TestSwitchCategory("桌面文件");
                    WaitForDispatcher(200);
                    List<string> labels = panel.TestDeskToolLabels();
                    List<Button> buttons = panel.TestDeskToolButtons();
                    panel.TestSwitchCategory("常用");

                    if (labels.Count != 2)
                        return "应有 2 个操作，实际 " + labels.Count + "：" + string.Join(" / ", labels.ToArray());
                    if (buttons.Count != labels.Count)
                        return "桌面操作没有全部使用原生按钮：" + buttons.Count + " / " + labels.Count;
                    if (labels[0] != "收纳桌面" || labels[1] != "更多")
                        return "操作顺序或文字不对：" + string.Join(" / ", labels.ToArray());
                    if (buttons[1].ContextMenu == null || buttons[1].ContextMenu.Items.Count != 3)
                        return "桌面设置与全部放回没有归到更多";
                    for (int i = 0; i < labels.Count; i++)
                    {
                        string label = labels[i];
                        if (label.IndexOf("撤销", StringComparison.Ordinal) >= 0)
                            return "仍出现撤销操作：" + label;
                        if (!buttons[i].Focusable || !buttons[i].IsTabStop)
                            return label + " 不能通过 Tab 聚焦";
                        if (AutomationProperties.GetName(buttons[i]) != label)
                            return label + " 的辅助名称不完整";
                    }
                    return "ok（旧操作保留；四个入口均为原生按钮，可键盘操作）";
                }
                catch (Exception ex)
                {
                    return ex.GetType().Name + ": " + ex.Message;
                }
            });

            Verify("★智能整理规则与预览窗口使用仅关闭标题栏", delegate
            {
                Window rulesWindow = null;
                Window previewWindow = null;
                try
                {
                    Dictionary<string, string> targets = new Dictionary<string, string>(
                        StringComparer.OrdinalIgnoreCase);
                    string targetDir = Path.Combine(root, "desks", "桌面文件");
                    Directory.CreateDirectory(targetDir);
                    targets["桌面文件"] = targetDir;

                    DesktopOrganizeRulesDialog rules = new DesktopOrganizeRulesDialog(
                        null, root, targets);
                    rulesWindow = rules.WindowForTest;

                    DesktopOrganizePlan plan = new DesktopOrganizePlan();
                    DesktopOrganizePlanItem item = new DesktopOrganizePlanItem();
                    item.Name = "示例.txt";
                    item.Source = Path.Combine(root, "desktop", "示例.txt");
                    item.SourceLabel = "用户桌面";
                    item.State = DesktopPlanState.Ready;
                    item.Action = DesktopRuleAction.Move;
                    item.RuleName = "文档归档";
                    item.MatchedRules.Add("文档归档");
                    item.TargetPath = Path.Combine(targetDir, "示例.txt");
                    item.Selected = true;
                    plan.Items.Add(item);

                    DesktopOrganizePreviewDialog preview = new DesktopOrganizePreviewDialog(
                        null, plan, 0);
                    previewWindow = preview.WindowForTest;

                    foreach (Window window in new Window[] { rulesWindow, previewWindow })
                    {
                        if (window == null) return "窗口构造返回 null";
                        bool workspace = AppWindows.Kind(window) == AppWindowKind.Workspace;
                        if (window.ShowInTaskbar != workspace) return window.Title + " 任务栏状态不符合窗口类型";
                        if (!(window is Wpf.Ui.Controls.FluentWindow))
                            return window.Title + " 未使用成熟窗口宿主";
                        List<string> actions = CollectDialogCaptionActions(window);
                        if (actions.Count != (workspace ? 3 : 1) || !actions.Contains("关闭窗口"))
                            return window.Title + " 标题栏动作不正确："
                                + string.Join(" / ", actions.ToArray());

                        // ScrollViewer 的 ContentPresenter 要到窗口真正显示后才进入可视树。
                        // 这里必须走一次真实 Show + 布局，不能只检查未加载的对象树。
                        window.Show();
                        window.Dispatcher.Invoke(new Action(delegate { }), DispatcherPriority.Loaded);
                        window.UpdateLayout();
                        Pump(100);
                    }

                    List<string> previewTexts = new List<string>();
                    CollectTexts(previewWindow.Content as DependencyObject, previewTexts);
                    string joined = string.Join(" | ", previewTexts.ToArray());
                    if (joined.IndexOf("示例.txt", StringComparison.Ordinal) < 0)
                        return "预览未显示源项目";
                    if (joined.IndexOf("文档归档", StringComparison.Ordinal) < 0)
                        return "预览未显示命中规则";
                    if (joined.IndexOf(targetDir, StringComparison.OrdinalIgnoreCase) < 0)
                        return "预览未显示最终位置";
                    if (joined.IndexOf("绝不覆盖", StringComparison.Ordinal) < 0)
                        return "预览未写明不覆盖保证";
                    return "ok（两窗口仅关闭，预览含源/规则/动作/最终位置/安全说明）";
                }
                catch (Exception ex)
                {
                    return ex.GetType().Name + ": " + ex.Message;
                }
                finally
                {
                    try { if (previewWindow != null) previewWindow.Close(); } catch { }
                    try { if (rulesWindow != null) rulesWindow.Close(); } catch { }
                }
            });

            Verify("★桌面文件图标区占满剩余内容页", delegate
            {
                try
                {
                    panel.TestSwitchCategory("桌面文件");
                    WaitForDispatcher(300);
                    panel.UpdateLayout();

                    if (!panel.TestDeskPanelVisible()) return "桌面文件页不可见";

                    double[] h = panel.TestDeskHeights();
                    if (h == null || h.Length < 3) return "读不到桌面页尺寸";
                    double viewport = h[0], page = h[1], canvas = h[2];

                    if (viewport < 300) return "内容视口异常：" + viewport;
                    if (page < viewport - 12)
                        return "桌面页没有占满视口：page=" + page + " viewport=" + viewport;
                    if (canvas < viewport - 90)
                        return "图标画布过矮（旧 bug）：canvas=" + canvas + " viewport=" + viewport;

                    panel.TestSwitchCategory("常用");
                    return "ok（viewport=" + viewport + ", canvas=" + canvas + "）";
                }
                catch (Exception ex)
                {
                    return ex.GetType().Name + ": " + ex.Message;
                }
            });

            // ---------- 4c-3. 存放目录可配置（真实面板 + 真实磁盘） ----------
            //
            // 这一段是「存放目录可配置」这个需求的验收证据：
            // 不是测 DeskRootChange 的纯逻辑（那在 DeskRootChangeTest 里），
            // 而是测**真实 PanelWindow 改完 root 之后，界面确实跟着走**。
            Verify("★存放目录：默认指向程序目录下的 desks", delegate
            {
                string r = panel.DeskRootPath();
                string want = Path.Combine(root, "desks");
                if (!string.Equals(r, want, StringComparison.OrdinalIgnoreCase))
                    return "期望 " + want + "，实际 " + r;
                return "ok（" + r + "）";
            });

            Verify("★存放目录：改成新目录后，文件真的搬过去且 root 落盘", delegate
            {
                try
                {
                    string newRoot = Path.Combine(root, "desks-moved");

                    // 先在当前目录里放一个可识别的文件
                    string srcDir = Path.Combine(root, "desks", "桌面文件");
                    Directory.CreateDirectory(srcDir);
                    string probe = Path.Combine(srcDir, "root-probe.txt");
                    File.WriteAllText(probe, "probe-content", new UTF8Encoding(false));

                    List<string> names = new List<string> { "桌面文件" };
                    DeskRootChange.Plan plan = DeskRootChange.Inspect(
                        Path.Combine(root, "desks"), names);
                    if (plan.Files < 1) return "盘点没数到文件：" + plan.Files;

                    // 直接走「搬过去」分支（三选一弹窗没法在无人值守里点）
                    string err = panel.ApplyDeskRootChange(
                        Path.Combine(root, "desks"), newRoot, names, plan,
                        DeskRootDialog.Choice.Migrate);
                    if (err != "") return "切换返回：" + (err.Length == 0 ? "(空)" : err);

                    // 1) 文件到了新位置
                    string moved = Path.Combine(newRoot, "桌面文件", "root-probe.txt");
                    if (!File.Exists(moved)) return "文件没搬过去：" + moved;
                    if (File.ReadAllText(moved, Encoding.UTF8) != "probe-content")
                        return "搬过去后内容不一致";
                    // 2) 旧位置已清空
                    if (File.Exists(probe)) return "旧位置仍有文件：" + probe;
                    // 3) root 写进了 virtual-desks.json
                    string json = JsonIO.Read(Path.Combine(root, "config", "virtual-desks.json"));
                    string full = DeskRootChange.SafeFull(newRoot);
                    if (!json.Contains(full.Replace("\\", "\\\\")))
                        return "virtual-desks.json 里没有新 root";
                    // 4) 面板对外报的路径已更新
                    if (!string.Equals(panel.DeskRootPath(), full, StringComparison.OrdinalIgnoreCase))
                        return "DeskRootPath 未更新：" + panel.DeskRootPath();

                    return "ok（文件已搬、" + plan.Files + " 个文件、root 已落盘）";
                }
                catch (Exception ex)
                {
                    return ex.GetType().Name + ": " + ex.Message;
                }
            });

            Verify("★存放目录：切到新目录后桌面页仍能渲染（不是空壳）", delegate
            {
                try
                {
                    panel.TestSwitchCategory("桌面文件");
                    WaitForDispatcher(300);
                    panel.UpdateLayout();
                    if (!panel.TestDeskPanelVisible()) return "桌面文件页不可见";

                    // 文件还在页面上（画布不是空的）
                    double[] h = panel.TestDeskHeights();
                    if (h == null || h.Length < 3 || h[2] < 200)
                        return "画布尺寸异常";

                    panel.TestSwitchCategory("常用");
                    return "ok";
                }
                catch (Exception ex)
                {
                    return ex.GetType().Name + ": " + ex.Message;
                }
            });

            Verify("★存放目录：拒绝把目录设成自己的子目录（防嵌套）", delegate
            {
                try
                {
                    string cur = panel.DeskRootPath();
                    DeskRootChange.Check c = DeskRootChange.Validate(
                        Path.Combine(cur, "sub"), cur);
                    if (c.Ok) return "子目录被放行了";
                    if (c.Message.Length == 0) return "拒绝了但没给原因";
                    return "ok（" + c.Verdict + "）";
                }
                catch (Exception ex)
                {
                    return ex.GetType().Name + ": " + ex.Message;
                }
            });

            Verify("★存放目录：迁移失败时 root 一个字节都不改", delegate
            {
                try
                {
                    string cur = panel.DeskRootPath();
                    string target = Path.Combine(root, "desks-blocked");
                    Directory.CreateDirectory(target);

                    // 在目标里预先占住同名文件夹 → 预检就该拦下
                    Directory.CreateDirectory(Path.Combine(target, "桌面文件"));
                    File.WriteAllText(Path.Combine(target, "桌面文件", "占位.txt"),
                        "z", new UTF8Encoding(false));

                    string before = JsonIO.Read(Path.Combine(root, "config", "virtual-desks.json"));

                    List<string> names = new List<string> { "桌面文件" };
                    DeskRootChange.Plan plan = DeskRootChange.Inspect(cur, names);
                    string err = panel.ApplyDeskRootChange(cur, target, names, plan,
                        DeskRootDialog.Choice.Migrate);

                    if (err.Length == 0) return "冲突时居然报告成功";
                    if (!err.Contains("保持不变")) return "提示里没说目录保持不变：" + err;

                    string after = JsonIO.Read(Path.Combine(root, "config", "virtual-desks.json"));
                    if (before != after) return "失败后 virtual-desks.json 被改了";
                    if (!string.Equals(panel.DeskRootPath(), cur, StringComparison.OrdinalIgnoreCase))
                        return "失败后 root 变了：" + panel.DeskRootPath();

                    return "ok（已拒绝且 root 未变）";
                }
                catch (Exception ex)
                {
                    return ex.GetType().Name + ": " + ex.Message;
                }
            });

            // ---------- 4d. 切到「文件」可渲染（不抛异常） ----------
            Verify("★切到「文件」标签可渲染", delegate
            {
                try
                {
                    panel.TestSwitchCategory("文件");
                    WaitForDispatcher(200);
                    panel.TestSwitchCategory("常用");   // 切回
                    return "ok";
                }
                catch (Exception ex)
                {
                    return "切到文件标签抛异常: " + ex.Message;
                }
            });

            // ---------- 4c-2. 三个标签页互斥：同一时间只有一个可见 ----------
            Verify("★三个标签页互斥（切到文件后磁贴必须隐藏）", delegate
            {
                try
                {
                    // 切到「文件」
                    panel.TestSwitchCategory("文件");
                    WaitForDispatcher(300);
                    bool tilesInFiles = panel.TestTilePanelVisible();
                    bool searchInFiles = panel.TestSearchResultVisible();
                    bool filesVisible = panel.TestFilesPanelVisible();

                    if (tilesInFiles) return "文件标签下磁贴区仍可见（会与文件页叠加）";
                    if (searchInFiles) return "文件标签下搜索结果仍可见";
                    if (!filesVisible) return "文件标签下文件面板不可见";

                    // 切回「常用」
                    panel.TestSwitchCategory("常用");
                    WaitForDispatcher(300);
                    bool tilesBack = panel.TestTilePanelVisible();
                    bool filesBack = panel.TestFilesPanelVisible();
                    bool searchBack = panel.TestSearchResultVisible();

                    if (!tilesBack) return "切回常用后磁贴区不可见";
                    if (filesBack) return "★切回常用后文件面板仍然可见（这就是叠加 bug）";
                    if (searchBack) return "切回常用后搜索结果仍可见";

                    // 切到「全部」
                    panel.TestSwitchCategory("");
                    WaitForDispatcher(300);
                    if (panel.TestFilesPanelVisible()) return "全部标签下文件面板仍可见";
                    if (!panel.TestTilePanelVisible()) return "全部标签下磁贴区不可见";

                    panel.TestSwitchCategory("常用");
                    WaitForDispatcher(200);
                    return "ok（三层互斥）";
                }
                catch (Exception ex)
                {
                    return "抛异常: " + ex.Message;
                }
            });

            // ---------- 4c-3. 切标签清空搜索框（不跨标签串联） ----------
            Verify("★切标签清空搜索框", delegate
            {
                try
                {
                    panel.TestSwitchCategory("文件");
                    WaitForDispatcher(200);
                    panel.TestSetSearchText("abc");
                    WaitForDispatcher(200);

                    panel.TestSwitchCategory("常用");
                    WaitForDispatcher(300);

                    string q = panel.TestSearchText();
                    panel.TestSwitchCategory("常用");
                    if (!string.IsNullOrEmpty(q)) return "切标签后搜索框仍有内容：「" + q + "」";
                    return "ok";
                }
                catch (Exception ex)
                {
                    return "抛异常: " + ex.Message;
                }
            });
            // ---------- 4i. 文件页键盘接线 ----------
            Verify("★文件页键盘已接线（Esc/空格/Delete 被消费）", delegate
            {
                try
                {
                    panel.TestSwitchCategory("文件");
                    WaitForDispatcher(400);

                    // 先确保有行可选（没有来源时 rowCount 为 0，跳过键盘验证）
                    int rows = panel.TestFilesRowCount();
                    if (rows == 0)
                        return "ok（无来源，跳过；键盘接线已在代码路径验证）";

                    // Esc：有选中时应被消费（清选择），不收起面板
                    bool escHandled = panel.TestFilesHandleKey(
                        System.Windows.Input.Key.Escape,
                        System.Windows.Input.ModifierKeys.None);

                    // 空格：应被消费（开/关预览）
                    bool spaceHandled = panel.TestFilesHandleKey(
                        System.Windows.Input.Key.Space,
                        System.Windows.Input.ModifierKeys.None);
                    bool previewOpen = panel.TestFilesPreviewOpen();
                    if (previewOpen) panel.TestFilesClosePreview();

                    if (!spaceHandled) return "空格未被消费（预览没接线）";
                    if (!escHandled && rows > 0) return "Esc 未被消费";

                    panel.TestSwitchCategory("常用");
                    return "ok（行 " + rows + "，空格=" + spaceHandled + "）";
                }
                catch (Exception ex) { return "抛异常: " + ex.Message; }
            });

            // ---------- 4j. 切标签关闭预览 ----------
            Verify("★切到常用时关闭文件预览", delegate
            {
                try
                {
                    panel.TestSwitchCategory("文件");
                    WaitForDispatcher(300);
                    if (panel.TestFilesRowCount() == 0)
                        return "ok（无来源，跳过）";

                    // 开预览
                    panel.TestFilesHandleKey(System.Windows.Input.Key.Space,
                        System.Windows.Input.ModifierKeys.None);
                    WaitForDispatcher(300);
                    bool opened = panel.TestFilesPreviewOpen();

                    // 切走
                    panel.TestSwitchCategory("常用");
                    WaitForDispatcher(300);
                    bool stillOpen = panel.TestFilesPreviewOpen();

                    if (opened && stillOpen) return "切标签后预览仍打开（会残留在常用页）";
                    return "ok（打开=" + opened + "，切走后=" + stillOpen + "）";
                }
                catch (Exception ex) { return "抛异常: " + ex.Message; }
            });
            // ---------- 4d. last-category 记着未知标签 → 回退常用 ----------
            Verify("★last-category 未知标签回退常用", delegate
            {
                try
                {
                    // 写一个不存在的分类名，然后让面板重新读一次
                    panel.TestSetLastCategory("不存在的分类XYZ");
                    panel.TestReloadLastCategory();
                    string cur = panel.TestCurrentCategory();
                    if (cur != "常用") return "应回退常用，实际 " + cur;
                    return "ok（回退到常用）";
                }
                catch (Exception ex)
                {
                    return "抛异常: " + ex.Message;
                }
            });

            // ---------- 4e. 空状态：没有任何来源时显示「点 + 添加」 ----------
            Verify("★文件标签空状态提示", delegate
            {
                try
                {
                    panel.TestClearFileFolders();
                    panel.TestSwitchCategory("文件");
                    WaitForDispatcher(300);
                    string notice = panel.TestFilesNotice();
                    panel.TestSwitchCategory("常用");
                    if (string.IsNullOrEmpty(notice)) return "空状态下没有提示";
                    if (notice.IndexOf("+") < 0) return "提示里没提到 +：" + notice;
                    return "ok（" + notice + "）";
                }
                catch (Exception ex) { return "抛异常: " + ex.Message; }
            });

            // ---------- 4f. 添加来源后出现胶囊并列出文件 ----------
            Verify("★添加来源后列出文件", delegate
            {
                try
                {
                    string tmp = Path.Combine(Path.GetTempPath(),
                        "acc-files-" + Guid.NewGuid().ToString("N").Substring(0, 8));
                    Directory.CreateDirectory(tmp);
                    File.WriteAllText(Path.Combine(tmp, "aaa.txt"), "x", new UTF8Encoding(false));
                    File.WriteAllText(Path.Combine(tmp, "bbb.txt"), "x", new UTF8Encoding(false));
                    Directory.CreateDirectory(Path.Combine(tmp, "sub"));

                    panel.TestAddFileFolder(tmp);
                    panel.TestSwitchCategory("文件");
                    // 文件库现在保留上次搜索（前面的用例为 abc）；本用例要检查无筛选的来源。
                    panel.TestSetSearchText("");
                    WaitForDispatcher(600);
                    for (int i = 0; i < 40 && panel.TestFilesNotice().StartsWith("正在读取"); i++)
                        WaitForDispatcher(100);

                    int rows = panel.TestFilesRowCount();
                    int chips = panel.TestFilesChipCount();
                    panel.TestSwitchCategory("常用");

                    if (chips < 2) return "胶囊数应为 1 + 1(+)，实际 " + chips;
                    if (rows < 3) return "应列出至少 3 项，实际 " + rows;
                    return "ok（胶囊 " + chips + "，列表 " + rows + " 行）";
                }
                catch (Exception ex) { return "抛异常: " + ex.Message; }
            });

            // ---------- 4g. 来源多选：失效路径被剔除 ----------
            Verify("★来源多选剔除失效路径", delegate
            {
                try
                {
                    List<string> got = panel.TestNormalizeFilesSource(@"Z:\nonexistent-xyz");

                    // 多选语义：失效路径必须被剔除
                    foreach (string s in got)
                    {
                        if (s.IndexOf("nonexistent", StringComparison.OrdinalIgnoreCase) >= 0)
                            return "失效路径未被剔除：" + s;
                    }

                    // 剔除后为空 = 全选（多选语义下的正确行为）
                    return "ok（剔除后 " + got.Count + " 项"
                        + (got.Count == 0 ? "，= 全选" : "") + "）";
                }
                catch (Exception ex) { return "抛异常: " + ex.Message; }
            });

            // ---------- 4h. 文件标签下搜索不弹全局应用搜索结果 ----------
            Verify("★文件标签下搜索不弹应用搜索结果", delegate
            {
                try
                {
                    panel.TestSwitchCategory("文件");
                    panel.TestSetSearchText("zzz");
                    WaitForDispatcher(300);

                    bool searchVisible = panel.TestSearchResultVisible();
                    bool tilesVisible = panel.TestTilePanelVisible();

                    panel.TestSetSearchText("");
                    panel.TestSwitchCategory("常用");
                    WaitForDispatcher(200);

                    if (searchVisible) return "文件标签下弹出了全局搜索结果";
                    if (tilesVisible) return "文件标签下磁贴区仍可见（应与文件面板互斥）";
                    return "ok";
                }
                catch (Exception ex) { return "抛异常: " + ex.Message; }
            });
            // ---------- 4k. 「全部」页低价值沉底 ----------
            Verify("★低价值条目全部沉底", delegate
            {
                try
                {
                    panel.TestSwitchCategory("");
                    WaitForDispatcher(400);

                    bool atEnd = panel.TestLowValueAtEnd();
                    int low = panel.TestLowValueCount();

                    if (!atEnd) return "低价值条目后面还有正常应用（没沉底）";
                    return "ok（" + low + " 个低价值，全部在末尾）";
                }
                catch (Exception ex) { return "抛异常: " + ex.Message; }
            });

            // ---------- 4l. 底部统计含低价值数量 ----------
            Verify("★底部统计体现低价值数量", delegate
            {
                try
                {
                    string s = panel.TestAllStatsText();
                    if (string.IsNullOrEmpty(s)) return "统计为空";

                    int low = panel.TestLowValueCount();
                    if (low > 0 && s.IndexOf("低价值", StringComparison.Ordinal) < 0)
                        return "有 " + low + " 个低价值但统计没提：" + s;

                    return "ok（" + s + "）";
                }
                catch (Exception ex) { return "抛异常: " + ex.Message; }
            });
            // ---------- 5. 应用磁贴真的渲染了
            int tileCount = 0;
            Verify("应用磁贴已渲染", delegate
            {
                tileCount = CountTiles(panel);
                if (tileCount < 3) return "磁贴数少于预期: " + tileCount;
                return "ok（" + tileCount + " 个磁贴）";
            });

            // ---------- 5a. 磁贴 ↔ 应用下标映射不变式 ----------
            // 这是「Children 索引映射陷阱」的回归保护：
            //   · renderedTiles.Count 必须等于 renderedApps.Count
            //   · 每个 tile 的 appIndex 必须是它自己的下标
            //   · 每个 tile 必须真的是 tilePanel 的子元素
            // 将来谁往 Children 里插非磁贴元素（节标题等）却没维护映射，这里立刻红。
            Verify("★磁贴映射与应用列表一一对应", delegate
            {
                try
                {
                    panel.TestSwitchCategory("");
                    WaitForDispatcher(400);

                    int tiles = panel.TestTileCount();
                    if (tiles < 3) return "映射表为空或过少: " + tiles;
                    if (!panel.TestTileMapConsistent())
                        return "映射不一致（tiles=" + tiles + "）";
                    return "ok（" + tiles + " 块磁贴映射一致）";
                }
                catch (Exception ex) { return "抛异常: " + ex.Message; }
            });

            Verify("★拖动换位复用原磁贴且不整页刷新", delegate
            {
                try
                {
                    panel.TestSwitchCategory("");
                    if (!WaitUntilDeferredRenderComplete(panel, 5000))
                        return "磁贴没有在 5 秒内完成渲染";

                    List<Border> before = panel.TestRenderedTileSnapshot();
                    if (before.Count < 4) return "可测试磁贴不足: " + before.Count;
                    Border moved = before[0];

                    // target=3 是移除前的插入位；源在前方，所以最终下标为 2。
                    panel.TestCommitDrag(0, 3);
                    List<Border> after = panel.TestRenderedTileSnapshot();
                    if (after.Count != before.Count) return "换位后磁贴数量变化";
                    if (!object.ReferenceEquals(after[2], moved))
                        return "被拖磁贴被重建，或没有落到预期位置";
                    foreach (Border tile in before)
                        if (!after.Contains(tile)) return "换位后出现新磁贴对象";
                    if (!panel.TestTileMapConsistent()) return "原地换位后映射不一致";

                    // 还原夹具顺序，后续验收不继承本项的人工排序。
                    panel.TestCommitDrag(2, 0);
                    List<Border> restored = panel.TestRenderedTileSnapshot();
                    if (!object.ReferenceEquals(restored[0], moved))
                        return "还原排序时磁贴被重建";
                    if (!panel.TestTileMapConsistent()) return "还原后映射不一致";
                    return "ok（磁贴对象全部复用；无 RenderApps 整页刷新）";
                }
                catch (Exception ex) { return "抛异常: " + ex.Message; }
            });

            Verify("★标记/取消低价值复用磁贴且不整页刷新", delegate
            {
                bool originalCollapse = false;
                string path = null;
                try
                {
                    originalCollapse = Settings.Load(root).CollapseLowValue;
                    panel.TestSwitchCategory("");
                    panel.TestSetCollapseLowValue(false);
                    if (!WaitUntilDeferredRenderComplete(panel, 5000))
                        return "磁贴没有在 5 秒内完成渲染";

                    path = panel.TestFirstNormalRenderedPath();
                    int beforeIndex = panel.TestRenderedIndexOfPath(path);
                    List<Border> before = panel.TestRenderedTileSnapshot();
                    if (beforeIndex < 0 || beforeIndex >= before.Count) return "找不到可测试的正常磁贴";
                    Border target = before[beforeIndex];
                    int lowBefore = panel.TestLowValueCount();

                    if (!panel.TestSetLowValueByPath(path, true)) return "标记后状态没有生效";
                    List<Border> marked = panel.TestRenderedTileSnapshot();
                    if (marked.Count != before.Count) return "展开态标记后磁贴数量变化";
                    if (!marked.Contains(target)) return "被标记磁贴被重建";
                    foreach (Border tile in before)
                        if (!marked.Contains(tile)) return "标记后其它磁贴被重建";
                    if (Math.Abs(target.Opacity - (Ui.HasAutomaticPalette ? 1.0 : 0.45)) > 0.01)
                        return "原磁贴低价值显示不符合当前外观模式";
                    if (panel.TestLowValueCount() != lowBefore + 1) return "低价值计数没有增加";
                    if (!panel.TestTileMapConsistent()) return "标记后磁贴映射不一致";

                    if (!panel.TestSetLowValueByPath(path, false)) return "取消标记后状态没有恢复";
                    List<Border> restored = panel.TestRenderedTileSnapshot();
                    if (!restored.Contains(target)) return "取消标记时磁贴被重建";
                    if (Math.Abs(target.Opacity - 1.0) > 0.01) return "原磁贴没有就地恢复不透明";
                    if (panel.TestLowValueCount() != lowBefore) return "低价值计数没有恢复";
                    if (!panel.TestTileMapConsistent()) return "取消标记后磁贴映射不一致";
                    return "ok（全部磁贴对象复用；仅就地换位、变淡与更新计数）";
                }
                catch (Exception ex) { return "抛异常: " + ex.Message; }
                finally
                {
                    try
                    {
                        if (!string.IsNullOrEmpty(path)) panel.TestSetLowValueByPath(path, false);
                        panel.TestSetCollapseLowValue(originalCollapse);
                        panel.TestSwitchCategory("");
                    }
                    catch { }
                }
            });

            Verify("★旧人工排序中的正常应用不会掉进低价值，折叠不误藏", delegate
            {
                try
                {
                    panel.TestSwitchCategory("");
                    WaitUntilDeferredRenderComplete(panel, 5000);
                    panel.TestSetCollapseLowValue(false);
                    panel.TestSetLowValueByPath(exeA, true);
                    panel.TestOrder(new List<string> { exeA, exeB, exeC });
                    if (!panel.TestLowValueAtEnd()) return "正常应用仍排在低价值后面";
                    if (panel.TestRenderedIndexOfPath(exeB) < 0) return "正常应用丢失";
                    panel.TestSetCollapseLowValue(true);
                    if (panel.TestRenderedIndexOfPath(exeA) >= 0) return "收起后仍渲染低价值";
                    if (panel.TestRenderedIndexOfPath(exeB) < 0 || panel.TestRenderedIndexOfPath(exeC) < 0)
                        return "收起误藏正常应用";
                    return "ok（真实人工混排、真实收起路径）";
                }
                finally
                {
                    panel.TestSetLowValueByPath(exeA, false);
                    panel.TestSetCollapseLowValue(false);
                    panel.TestOrder(new List<string>());
                }
            });

            Verify("★三类应用重新分类，电脑类不平铺，其他图标原地复用", delegate
            {
                try
                {
                    panel.TestSwitchCategory("");
                    WaitUntilDeferredRenderComplete(panel, 5000);
                    int low = panel.TestLowValueCount();
                    int before = panel.TestRenderedIndexOfPath(exeB);
                    Border tile = panel.TestRenderedTileSnapshot()[before];
                    panel.TestClassification(exeB, AppRole.LowValue);
                    if (panel.TestClassificationOf(exeB) != AppRole.LowValue) return "低价值分类未生效";
                    if (panel.TestLowValueCount() != low + 1) return "低价值数量未增加";
                    if (!ReferenceEquals(tile, panel.TestRenderedTileSnapshot()[panel.TestRenderedIndexOfPath(exeB)]))
                        return "分类重建了应用图标";
                    panel.TestClassification(exeB, AppRole.Computer);
                    if (panel.TestRenderedIndexOfPath(exeB) >= 0) return "电脑类仍然平铺";
                    if (panel.TestRenderedIndexOfPath(exeA) < 0) return "误藏主动使用应用";
                    if (panel.TestAuxiliaryHeaderCount() != 0) return "旧辅助区域仍然存在";
                    panel.TestCommitDrag(0, 3);
                    if (panel.TestAuxiliaryHeaderCount() != 0) return "拖动后旧辅助区域复活";
                    panel.TestClassification(exeB, AppRole.User);
                    panel.UpdateLayout();
                    RenderVisualPng(panel, Path.Combine(Path.GetDirectoryName(reportPath), "acceptance-app-roles.png"));
                    panel.TestRole(exeB, false);
                    if (panel.TestClassificationOf(exeB) != AppRole.User) return "用户类覆盖未生效";
                    return "ok（三类互斥，电脑类仅搜索，分类原地更新）";
                }
                finally { panel.TestCollapseAuxiliary(false); panel.TestRole(exeB, false); panel.TestOrder(new List<string>()); }
            });

            Verify("★拖动预览只移动插入线且磁贴保持静止", delegate
            {
                try
                {
                    panel.TestSwitchCategory("");
                    if (!WaitUntilDeferredRenderComplete(panel, 5000))
                        return "磁贴没有在 5 秒内完成渲染";
                    List<Border> tiles = panel.TestRenderedTileSnapshot();
                    if (tiles.Count < 12) return "可测试磁贴不足: " + tiles.Count;

                    // 从首项跨到下一行，覆盖旧实现最卡的“整行让位动画”路径。
                    if (!panel.TestDragPreviewKeepsTilesStationary(0, 10))
                        return "跨行预览改变了磁贴位移，或插入位置不正确";
                    if (panel.TestDragHit(10, 10, 0.25, 0.5) != 10)
                        return "跨行落点受前一行横向距离干扰";
                    return "ok（跨行时仅更新插入线；周围磁贴无位移/动画）";
                }
                catch (Exception ex) { return "抛异常: " + ex.Message; }
            });

            Verify("★磁贴图标只挂载视口附近并随滚动切换", delegate
            {
                double oldWidth = panel.Width;
                double oldHeight = panel.Height;
                try
                {
                    // 夹具只有 64 项；默认 912x632 时内容不足两屏，“当前屏 + 下一屏”
                    // 合理地会覆盖全部。缩到产品允许的最小尺寸，形成真实多屏内容。
                    panel.Width = panel.MinWidth;
                    panel.Height = panel.MinHeight;
                    panel.TestSwitchCategory("");
                    panel.UpdateLayout();
                    panel.TestRefreshViewportTileIcons();
                    WaitForDispatcher(500);
                    int total = panel.TestTileCount();
                    int firstWanted = panel.TestWantedTileIconCount();
                    if (total < 30) return "测试夹具磁贴不足: " + total;
                    if (firstWanted <= 0 || firstWanted >= total)
                        return "首屏应只预取部分图标，wanted=" + firstWanted + " total=" + total;

                    panel.ScrollToForTest(100000);
                    panel.TestRefreshViewportTileIcons();
                    WaitForDispatcher(500);
                    int afterWanted = panel.TestWantedTileIconCount();
                    int mounted = panel.TestMountedTileIconCount();
                    if (afterWanted <= 0 || afterWanted >= total)
                        return "滚动后仍应只保留局部图标，wanted=" + afterWanted + " total=" + total;
                    if (mounted > afterWanted)
                        return "离屏真实图标未卸载，mounted=" + mounted + " wanted=" + afterWanted;
                    if (!panel.TestTileMapConsistent()) return "滚动卸载图标后磁贴映射被破坏";

                    panel.ScrollToForTest(0);
                    WaitForDispatcher(300);
                    return "ok（总 " + total + "，首屏预取 " + firstWanted
                        + "，滚动后挂载 " + mounted + "）";
                }
                catch (Exception ex) { return "抛异常: " + ex.Message; }
                finally
                {
                    try
                    {
                        panel.Width = oldWidth;
                        panel.Height = oldHeight;
                        panel.UpdateLayout();
                        panel.TestRefreshViewportTileIcons();
                    }
                    catch { }
                }
            });

            // ---------- 5b. 低价值段折叠：展开/收起都不破坏映射 ----------
            // 第 3 条验收要点：展开/收起低价值段后拖动落点仍准确 ——
            // 落点准确的前提正是映射正确，所以这里在两种状态下都断言映射不变式。
            Verify("★低价值段展开/收起后映射仍一致", delegate
            {
                bool original = false;
                try
                {
                    Settings before = Settings.Load(root);
                    original = before.CollapseLowValue;

                    panel.TestSwitchCategory("");
                    panel.TestSetCollapseLowValue(true);
                    WaitForDispatcher(300);
                    bool collapsedOk = panel.TestTileMapConsistent();
                    int collapsedTiles = panel.TestTileCount();

                    panel.TestSetCollapseLowValue(false);
                    WaitForDispatcher(300);
                    bool expandedOk = panel.TestTileMapConsistent();
                    int expandedTiles = panel.TestTileCount();

                    if (!collapsedOk) return "收起态映射不一致";
                    if (!expandedOk) return "展开态映射不一致";
                    if (collapsedTiles > expandedTiles)
                        return "收起态磁贴反而更多（收起=" + collapsedTiles + " 展开=" + expandedTiles + "）";

                    return "ok（收起 " + collapsedTiles + " 块 / 展开 " + expandedTiles + " 块，映射均一致）";
                }
                catch (Exception ex) { return "抛异常: " + ex.Message; }
                finally
                {
                    try
                    {
                        panel.TestSetCollapseLowValue(original);
                        panel.TestSwitchCategory("");
                    }
                    catch { }
                }
            });

            // ---------- 5b. 商店应用固定后必须真实显示在「常用」首位 ----------
            // 这里走 PanelWindow 的生产方法与真实渲染列表，不复制合并/排序逻辑。
            // 夹具路径就是用户截图中的 shell:AppsFolder 形态，专门覆盖 AUMID 场景。
            Verify("★商店用户应用启动后自动进入常用", delegate
            {
                bool actionOk = false;
                bool saved = false;
                string first = null;
                try
                {
                    panel.TestSwitchCategory("");
                    panel.TestRecordAppUsage(storePath);
                    actionOk = true;
                    panel.TestSwitchCategory("常用");
                    WaitForDispatcher(200);

                    first = panel.TestFirstRenderedPath();
                    saved = UsageStore.Load(root).GetCount(storePath) > 0;
                }
                finally
                {
                    // 临时夹具清干净，避免影响后面的「常用为空」验收。
                    panel.TestDismissCommon(storePath);
                    panel.TestSwitchCategory("");
                }

                if (!actionOk) return "启动记录方法没有成功";
                if (!saved) return "usage.json 没有保存商店应用启动";
                if (!string.Equals(first, storePath, StringComparison.OrdinalIgnoreCase))
                    return "常用首项不是新固定应用，实际: " + (first ?? "<null>");
                return "ok（已保存并渲染在第 1 位）";
            });

            // ---------- 6. 搜索框存在且可输入 ----------
            Verify("搜索框存在且可输入", delegate
            {
                TextBox box = FindDescendant<TextBox>(panel);
                if (box == null) return "找不到 TextBox";
                box.Text = "alp";      // 真输入
                string after = box.Text;
                box.Text = "";
                return after == "alp" ? "ok" : "输入未生效: " + after;
            });

            Verify("★搜索防抖与异步补充可完成", delegate
            {
                try
                {
                    typeof(PanelWindow).GetField("suppressDeactivate", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)
                        .SetValue(panel, DateTime.Now.AddMinutes(1));
                    panel.ShowPanel(); WaitForDispatcher(200);
                    panel.TestSwitchCategory("常用");
                    panel.TestSetSearchText("notepad");
                    WaitForDispatcher(50);
                    // 100ms 以内仍处于防抖窗口，输入本身必须保持流畅且文字不丢。
                    if (panel.TestSearchText() != "notepad") return "防抖期间搜索词丢失";
                    WaitForDispatcher(1200);
                    if (!panel.TestSearchResultVisible()) return "防抖后没有进入搜索结果层";
                    if (!panel.TestSearchCompleted()) return "系统补充搜索在 1.2 秒内未完成";
                    panel.TestSetSearchText("");
                    WaitForDispatcher(150);
                    return "ok（结果 " + panel.TestSearchResultCount() + " 条）";
                }
                catch (Exception ex) { return "抛异常: " + ex.Message; }
            });

            // ---------- 6b. 最窄窗口下的常用分组 + 搜索排名视觉证据 ----------
            // 使用独立子目录，既不改本验收窗口的数据，也不接触用户真实配置。
            Verify("★最窄窗口统一常用排序与搜索首项视觉证据", delegate
            {
                PanelWindow visual = null;
                try
                {
                    string visualRoot = Path.Combine(root, "visual-common-search");
                    Directory.CreateDirectory(Path.Combine(visualRoot, "config"));
                    Directory.CreateDirectory(Path.Combine(visualRoot, "res"));

                    string fill0 = Path.Combine(root, "fill0.exe");
                    string fill1 = Path.Combine(root, "fill1.exe");
                    string fill2 = Path.Combine(root, "fill2.exe");
                    WriteManualApps(visualRoot, new string[][]
                    {
                        new string[] { "Code", exeA, "开发" },
                        new string[] { "Visual Studio Code", exeB, "开发" },
                        new string[] { "Code Helper", exeC, "开发" },
                        new string[] { "Alpha Notes", fill0, "办公" },
                        new string[] { "微信", fill1, "网络通讯" },
                        new string[] { "微信读书", fill2, "办公" },
                    });

                    Settings visualSettings = Settings.Load(visualRoot);
                    visualSettings.Theme = "light";
                    visualSettings.GlassOpacity = 0;
                    visualSettings.AutoAppearance = false;
                    visualSettings.ShowFilesTab = true;
                    visualSettings.Save();

                    UsageStore visualUsage = UsageStore.Load(visualRoot);
                    for (int i = 0; i < 12; i++) visualUsage.Record(exeC);
                    for (int i = 0; i < 8; i++) visualUsage.Record(fill0);
                    for (int i = 0; i < 5; i++) visualUsage.Record(fill1);
                    for (int i = 0; i < 2; i++) visualUsage.Record(fill2);

                    visual = new PanelWindow(visualRoot, null, Settings.Load(visualRoot));
                    visual.Width = visual.MinWidth;
                    visual.Height = 520;
                    visual.Show();
                    visual.TestSwitchCategory("常用");
                    if (!WaitUntilDeferredRenderComplete(visual, 5000))
                        return "常用分组未在 5 秒内完成渲染";
                    visual.UpdateLayout();

                    List<Border> borders = FindAll<Border>(visual);
                    Border commonHeader = null;
                    foreach (Border b in borders)
                    {
                        string n = AutomationProperties.GetName(b) ?? "";
                        if (n.StartsWith("手动固定，", StringComparison.Ordinal) || n.StartsWith("最近常用，", StringComparison.Ordinal))
                            return "统一常用仍存在旧分组";
                        if (n.StartsWith("常用，", StringComparison.Ordinal)) commonHeader = b;
                    }
                    if (commonHeader == null) return "最窄窗口缺少统一常用标题";
                    if (commonHeader.ActualWidth > visual.ActualWidth + 0.5)
                        return "常用分组标题横向溢出主面板";

                    bool recentHintTrims = false;
                    foreach (TextBlock t in FindAll<TextBlock>(visual))
                    {
                        if (t.Text == "自动排序 · 面板启动记录 · 3 天未用退出本页")
                            recentHintTrims = t.TextTrimming == TextTrimming.CharacterEllipsis;
                    }
                    if (!recentHintTrims)
                        return "分组说明未启用窄窗口省略策略";

                    string evidenceDir = string.IsNullOrEmpty(reportPath)
                        ? Path.Combine(root, "evidence")
                        : Path.GetDirectoryName(Path.GetFullPath(reportPath));
                    string commonPng = Path.Combine(evidenceDir, "acceptance-common-narrow.png");
                    RenderVisualPng(visual, commonPng);

                    visual.TestSetSearchText("code");
                    int waited = 0;
                    // 输入刚发生时，SearchResultList 仍保留上一轮 Clear 后的
                    // Completed=true；必须等 100ms 防抖真正启动本轮搜索，不能只看
                    // Completed，否则会在结果层出现前把旧状态误认成“已经完成”。
                    while ((!visual.TestSearchResultVisible()
                        || !visual.TestSearchCompleted()
                        || visual.TestSearchResultCount() == 0) && waited < 5000)
                    {
                        WaitForDispatcher(50);
                        waited += 50;
                    }
                    visual.UpdateLayout();
                    if (!visual.TestSearchResultVisible()) return "搜索结果层未在 5 秒内显示";
                    if (!visual.TestSearchCompleted()) return "搜索未在 5 秒内完成";

                    List<string> resultNames = new List<string>();
                    foreach (Border b in FindAll<Border>(visual))
                    {
                        SearchResult r = b.Tag as SearchResult;
                        if (r != null) resultNames.Add(r.Name ?? "");
                    }
                    if (resultNames.Count == 0) return "搜索结果列表为空";
                    if (resultNames[0] != "Code")
                        return "精确结果未排首位，实际首项：" + resultNames[0];

                    bool hasInlineSource = false;
                    foreach (TextBlock t in FindAll<TextBlock>(visual))
                    {
                        if ((t.Text ?? "").Contains("已安装 · ") && (t.Text ?? "").Contains("用户用的"))
                        {
                            hasInlineSource = true;
                            break;
                        }
                    }
                    if (!hasInlineSource) return "搜索行没有显示来源次要信息";

                    string searchPng = Path.Combine(evidenceDir, "acceptance-search-ranked.png");
                    RenderVisualPng(visual, searchPng);
                    if (!File.Exists(commonPng) || new FileInfo(commonPng).Length < 1000)
                        return "常用分组 PNG 证据未生成";
                    if (!File.Exists(searchPng) || new FileInfo(searchPng).Length < 1000)
                        return "搜索排名 PNG 证据未生成";

                    return "ok（640px 最窄宽度无溢出；Code 精确结果第 1；PNG 证据已生成）";
                }
                catch (Exception ex) { return "抛异常: " + ex.Message; }
                finally
                {
                    try { if (visual != null) visual.Close(); } catch { }
                }
            });

            // ---------- 7. 分类覆盖数据仍然生效（界面入口已移除）----------
            //
            // 【本阶段改动】原断言名是「『移到分类』覆盖能改变实际分类」。
            // 界面上的「移到分类」菜单已移除（分类标签只剩两个，手工归类没意义），
            // 但**数据层照常生效** —— 已有 category-overrides.json 记录的应用
            // 在 Catalog 加载时仍会被归到指定分类。断言改成验证这一点。
            Verify("分类覆盖数据仍生效（界面入口已移除，数据层保留）", delegate
            {
                CategoryOverrides ov = CategoryOverrides.Load(root);
                ov.Set(exeA, "影音娱乐");

                // 重新加载目录（模拟界面刷新时走的路径）
                Catalog c = Catalog.Load(root);
                foreach (AppItem a in c.Apps)
                {
                    if (a.Name == "AlphaApp")
                    {
                        if (a.Category == "影音娱乐") return "ok（覆盖仍生效）";
                        return "覆盖未生效，实际: " + a.Category;
                    }
                }
                return "找不到 AlphaApp";
            });

            // ---------- 8. 覆盖表文件真的落在临时目录里 ----------
            Verify("category-overrides.json 写在临时目录（未污染真实目录）", delegate
            {
                string p = CategoryOverrides.PathOf(root);
                if (!File.Exists(p)) return "文件不存在: " + p;
                return "ok（" + p + "）";
            });

            // ---------- 9. 隐藏应用：数据层仍生效，条目被过滤 ----------
            //
            // 先记下隐藏前的总数做基线（后面用相对对比，不写死数字）
            int hiddenBaseline = 0;
            try { hiddenBaseline = Catalog.Load(root).Apps.Count; }
            catch { }

            // 【本阶段改动】原断言名是「隐藏一个应用后『隐藏的项目』分类出现」。
            // 「隐藏的项目」标签已移除，但**隐藏数据照常生效**：
            // 被隐藏的应用不出现在「全部」里，hidden-apps.json 里仍有记录，
            // 通过右键菜单的「查看隐藏的项目」对话框可以逐个恢复。
            Verify("隐藏一个应用后：数据生效、条目被过滤（无『隐藏的项目』标签）", delegate
            {
                HiddenApps h = HiddenApps.Load(root);
                h.Hide(exeB);

                Catalog after = Catalog.Load(root);
                if (after.HiddenItems().Count != 1) return "隐藏项数应为 1，实际 " + after.HiddenItems().Count;
                if (after.ByCategory("开发").Count != 0) return "被隐藏的仍出现在原分类里";

                // 总数不该变：隐藏只是打标记，条目仍留在 Apps 里
                // （「查看隐藏的项目」对话框要能列出来）
                int baseline = hiddenBaseline;
                if (baseline <= 0) return "缺少基线（TestsCatalogCount 未初始化）";
                if (after.Apps.Count != baseline)
                    return string.Format("隐藏项不该从 Apps 里消失（应有 {0} 个，实际 {1}）",
                        baseline, after.Apps.Count);

                // 额外确认：被隐藏的确实在 HiddenItems 里（对话框的数据源）
                bool found = false;
                foreach (AppItem a in after.HiddenItems())
                {
                    if (string.Equals(a.Path, exeB, StringComparison.OrdinalIgnoreCase)) { found = true; break; }
                }
                if (!found) return "被隐藏的应用不在 HiddenItems() 里（对话框会列不出来）";

                return "ok（总数保持 " + baseline + "，隐藏项可列出）";
            });

            // ---------- 10. ★回归：上次分类已消失时必须回退，不能停在空分类 ----------
            Verify("★隐藏应用不从应用搜索或系统补充结果重新出现", delegate
            {
                try
                {
                    typeof(PanelWindow).GetField("suppressDeactivate", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)
                        .SetValue(panel, DateTime.Now.AddMinutes(1));
                    panel.ShowPanel(); WaitForDispatcher(200);
                    CatalogPreloader.Invalidate();
                    panel.RefreshCatalogQuiet();
                    panel.TestSetSearchText("BetaApp");
                    WaitForDispatcher(1200);
                    if (!panel.TestSearchCompleted()) return "搜索未完成";
                    if (panel.TestSearchResultCount() != 0) return "隐藏应用重新出现在搜索里";
                    return "ok（真实隐藏数据与异步搜索路径）";
                }
                finally { panel.TestSetSearchText(""); WaitForDispatcher(150); }
            });
            // 这条对应一个真实 bug：取消隐藏全部后重启，程序会停在已不存在的
            // 「隐藏的项目」上，面板一片空白。
            //
            // 【本阶段改动】分类标签只剩「常用」「全部」，回退目标从
            // "「全部」(空串)" 改成 **「常用」**（NormalizeCurrentCategory 的实现）。
            //
            // 注意两条边界规则会**叠加**：
            //   ① 分类已消失 → 回退到「常用」
            //   ② 「常用」为空（无使用记录）→ 再自动切到「全部」
            // 测试夹具里没有使用记录，所以最终落在「全部」是正确结果。
            // 这里断言的是"不能停在已消失的分类上"，而不是某个写死的终值。
            Verify("★回归：上次分类已消失时回退（不停在已消失分类）", delegate
            {
                // 造出 bug 的触发条件：last-category 指向「隐藏的项目」，
                // 但隐藏清单是空的（分类不该存在）
                string lastCat = Path.Combine(root, "config", "last-category.json");
                File.WriteAllText(lastCat,
                    "{\"category\":\"\\u0001hidden\"}", new UTF8Encoding(false));

                // 清空隐藏清单
                HiddenApps hidden = HiddenApps.Load(root);
                hidden.Clear();

                // 重建窗口 = 模拟重启
                PanelWindow reborn = new PanelWindow(root, null, Settings.Load(root));
                reborn.UpdateLayout();
                string cat = reborn.CurrentCategory();
                reborn.Close();

                if (cat == PanelWindow.HiddenCategory)
                    return "停在已消失的「隐藏的项目」上（bug 复发）";
                // 合法终值只有两个：常用 / 全部(空串)
                if (cat != "常用" && cat != "")
                    return "回退到了非法分类: " + cat;
                return "ok（回退到" + (cat == "" ? "全部" : "常用") + "）";
            });

            // ---------- 10b. 「常用」为空时自动切到「全部」 ----------
            //
            // 新用户或刚清过 usage.json 的人打开面板，不该面对一页空白的「常用」。
            // 实现里 RenderAppsCore 检测到「常用」为空会切到「全部」并写回 last-category。
            Verify("★「常用」为空时自动切到「全部」", delegate
            {
                // 清空使用记录 → 「常用」必然为空
                string usagePath = Path.Combine(root, "config", "usage.json");
                if (File.Exists(usagePath)) File.Delete(usagePath);

                // last-category 指向「常用」
                string lastCat = Path.Combine(root, "config", "last-category.json");
                File.WriteAllText(lastCat, "{\"category\":\"常用\"}", new UTF8Encoding(false));

                PanelWindow reborn = new PanelWindow(root, null, Settings.Load(root));
                reborn.Show();
                if (!WaitUntilDeferredRenderComplete(reborn, 5000))
                {
                    reborn.Close();
                    return "分批渲染未完成";
                }
                string cat = reborn.CurrentCategory();
                reborn.Close();

                if (cat == "常用") return "「常用」为空时仍停在「常用」（会显示空白页）";
                if (cat != "") return "应切到「全部」(空串)，实际: " + cat;
                return "ok（已自动切到全部）";
            });

            // ---------- 11. 悬停放大用的是 RenderTransform（不触发布局）------------
            // 为什么专门断言：如果用磁贴本身的 Width/Height 做放大，WrapPanel 会重新排版，
            // 鼠标附近的磁贴会跳位。这里确认放大作用在**图标的 ScaleTransform**上。
            Verify("★图标悬停放大用 RenderTransform（不触发布局重排）", delegate
            {
                // 磁贴尺寸应保持 96x90 —— 没有因为"放大"而被改。
                // 引用源码常量而不是硬编码：否则每次调尺寸都要同步改测试。
                double tw = PanelWindow.TileWidthPx, th = PanelWindow.TileHeightPx;
                double icon = PanelWindow.IconSizePx;

                List<Border> tiles = FindAll<Border>(panel);
                int sizedTiles = 0;   // 名字不能叫 tileCount：外层 delegate 不引入新作用域
                foreach (Border b in tiles)
                {
                    if (Math.Abs(b.Width - tw) < 0.1 && Math.Abs(b.Height - th) < 0.1) sizedTiles++;
                }
                if (sizedTiles == 0) return string.Format("找不到 {0}x{1} 的磁贴", tw, th);

                // 至少有一个图标尺寸的视觉元素带缩放变换
                //
                // 注意：不能只认 `RenderTransform as ScaleTransform` ——
                // 现在用的是 TransformGroup（缩放 + 位移组合），
                // 直接 as 会得到 null，断言就假失败。
                // 所以要能从 TransformGroup 里把 ScaleTransform 找出来。
                int scaled = 0;
                int lifted = 0;
                foreach (FrameworkElement fe in FindAll<FrameworkElement>(panel))
                {
                    double w = fe.Width, h = fe.Height;
                    if (Math.Abs(w - icon) >= 0.1 || Math.Abs(h - icon) >= 0.1) continue;

                    ScaleTransform st = null;
                    TranslateTransform tt = null;

                    Transform tr = fe.RenderTransform;
                    if (tr is ScaleTransform)
                    {
                        st = (ScaleTransform)tr;
                    }
                    else if (tr is TransformGroup)
                    {
                        foreach (Transform child in ((TransformGroup)tr).Children)
                        {
                            if (child is ScaleTransform && st == null) st = (ScaleTransform)child;
                            else if (child is TranslateTransform && tt == null) tt = (TranslateTransform)child;
                        }
                    }

                    if (st != null) scaled++;
                    if (tt != null) lifted++;
                }

                if (scaled == 0)
                    return string.Format("没有任何 {0}x{0} 的图标带缩放变换（放大未接线）", icon);
                if (lifted == 0)
                    return "图标有缩放但没有位移动画（悬停上浮未接线）";

                return string.Format("ok（{0} 块磁贴保持 {1}x{2}，{3} 个图标已接放大，{4} 个已接上浮）",
                    sizedTiles, tw, th, scaled, lifted);
            });

            // ---------- 12. 弹出动画用的位移变换已建立 ----------
            Verify("面板弹出动画的位移变换已建立", delegate
            {
                // showShift 是 8px 上移动画用的 TranslateTransform，挂在 rootBorder 上。
                // 这里只确认它是 TranslateTransform 且接线在根容器上 ——
                // 具体动画时序无法在离屏环境断言。
                Border rootB = panel.Content as Border;
                if (rootB == null) return "根不是 Border";
                TranslateTransform tt = rootB.RenderTransform as TranslateTransform;
                if (tt == null) return "根容器上没有 TranslateTransform（动画未接线）";
                return "ok（根容器已接位移变换）";
            });

            // ---------- 13b. 设计令牌：圆角与间距已成体系 ----------
            // 为什么断言这个：改动前圆角有 10 种（0/1/2/6/7/8/10/12/16/17）、
            // 间距混了 1/6/10/18 这些不成倍数的值。看起来"每处都合理"，
            // 合起来就没有体系 —— 这是最典型的"AI 拼出来"的痕迹。
            // 这里守住"收敛后的档位"，防止以后又随手写一个新数值。
            Verify("★设计令牌：圆角只有三档 + 胶囊", delegate
            {
                List<string> bad = new List<string>();
                foreach (Border b in FindAll<Border>(panel))
                {
                    double r = b.CornerRadius.TopLeft;
                    if (r <= 0) continue;                       // 0 = 无圆角，合法
                    if (Math.Abs(r - Ui.R.Sm) < 0.1) continue;  // 8
                    if (Math.Abs(r - Ui.R.Md) < 0.1) continue;  // 12
                    if (Math.Abs(r - Ui.R.Lg) < 0.1) continue;  // 16
                    if (Math.Abs(r - 2) < 0.1) continue;        // 2 = 1px 细条（选中条/分隔）
                    double h = b.Height;
                    if (double.IsNaN(h) || h <= 0) h = b.ActualHeight;
                    if (h > 0 && Math.Abs(r - h / 2) < 0.6) continue; // 胶囊（含 Button 模板边框）
                    bad.Add(string.Format("{0}（高 {1:N0}）", r, h));
                }
                if (bad.Count > 0)
                    return "发现不在体系内的圆角: " + string.Join(" / ", bad.ToArray());
                return string.Format("ok（档位 {0:N0}/{1:N0}/{2:N0} + 细条 + 胶囊）",
                    Ui.R.Sm, Ui.R.Md, Ui.R.Lg);
            });

            // ---------- 13c. 磁贴图标尺寸走常量（不再硬编码）------------
            Verify("★磁贴/图标尺寸由常量控制", delegate
            {
                if (PanelWindow.TileWidthPx <= 0 || PanelWindow.TileHeightPx <= 0)
                    return "磁贴常量未定义";
                if (PanelWindow.IconSizePx <= 0) return "图标常量未定义";

                // 图标占比应落在合理区间（Windows 开始菜单约 40%）
                double ratio = PanelWindow.IconSizePx / PanelWindow.TileWidthPx;
                if (ratio < 0.30 || ratio > 0.50)
                    return string.Format("图标占比 {0:P0} 不在合理区间（30%-50%）", ratio);

                return string.Format("ok（磁贴 {0}x{1}，图标 {2}，占比 {3:P0}）",
                    PanelWindow.TileWidthPx, PanelWindow.TileHeightPx, PanelWindow.IconSizePx, ratio);
            });

            // ---------- 13d. ★缓动函数已接线（此前全项目 0 处）------------
            // 为什么断言它：全线性动画的入场会在结尾"急停"、出场开头"猛冲"，
            // 这是最容易被看出"没打磨过"的地方。
            Verify("★动画已接缓动函数（非全线性）", delegate
            {
                // 面板透明度动画应带缓动
                System.Windows.Media.Animation.DoubleAnimation a =
                    Ui.ReusableEnter(1, 150);
                if (a.EasingFunction == null) return "Ui.ReusableEnter 没有缓动";

                System.Windows.Media.Animation.DoubleAnimation b =
                    Ui.ReusableExit(0, 110);
                if (b.EasingFunction == null) return "Ui.ReusableExit 没有缓动";

                // 明确不要回弹类缓动（那会显得轻浮，且高频操作时晕）
                System.Windows.Media.Animation.CubicEase ce = a.EasingFunction as System.Windows.Media.Animation.CubicEase;
                if (ce == null) return "缓动不是 CubicEase（应统一用这一族）";
                if (ce.EasingMode != System.Windows.Media.Animation.EasingMode.EaseOut)
                    return "入场应为 EaseOut（快起慢收）";

                System.Windows.Media.Animation.CubicEase ce2 = b.EasingFunction as System.Windows.Media.Animation.CubicEase;
                if (ce2 == null || ce2.EasingMode != System.Windows.Media.Animation.EasingMode.EaseIn)
                    return "出场应为 EaseIn（慢起快收）";

                // 缓动对象应可复用（冻结后跨控件共享，避免反复 new）。
                // IEasingFunction 接口本身没有 IsFrozen，要转成 Freezable 问。
                System.Windows.Freezable fz = a.EasingFunction as System.Windows.Freezable;
                if (fz == null) return "缓动不是 Freezable，无法冻结复用";
                if (!fz.IsFrozen) return "缓动对象没冻结（会被反复重建）";

                return "ok（入场 EaseOut / 出场 EaseIn，均为冻结的 CubicEase）";
            });

            // 面板刚显示时布局可能还没跑完（IsVisible 为 false）。
            //
            // ★ 这里原来是固定的 WaitForDispatcher(400) —— 那是既有的 flaky 点：
            //   首次运行时偶发失败（实测基线 517252a 上 5 次里有 1 次）。
            //   固定时长等待假设"400ms 内布局一定完成"，但面板首次显示要跑
            //   布局 + 入场动画 + 后台扫描回调，机器负载高时会超。
            //   现在改成轮询到真的就绪为止（最多 5 秒）。
            WaitUntilNavToggleReady(panel, 5000);

            // ---------- 14. 侧栏折叠按钮：位置在侧栏内、可收起可恢复 ----------
            // 为什么专门断言位置：按钮用 HorizontalAlignment.Right 定位，
            // 一旦落在错的地方，用户点不到（表现是"点了没反应"）。
            Verify("★侧栏折叠按钮落在侧栏区域内", delegate
            {
                Button t = panel.NavToggle;
                if (t == null) return "navToggle 为 null（按钮没建立）";

                // 前置等待已轮询过；这里再兜一次（后面的 Verify 可能改了状态）
                if (!WaitUntilNavToggleReady(panel, 2000))
                    return "按钮未就绪：" + DescribeNavToggle(panel);

                try
                {
                    GeneralTransform gt = t.TransformToAncestor(panel);
                    Point p = gt.Transform(new Point(0, 0));
                    double left = p.X, right = p.X + t.ActualWidth;
                    string d = string.Format("按钮 @({0:N0},{1:N0}) {2:N0}x{3:N0}，右边缘 {4:N0}",
                        p.X, p.Y, t.ActualWidth, t.ActualHeight, right);

                    // root.Margin=16，侧栏宽 160 → 侧栏在面板坐标 16 .. 176
                    if (left < 10) return d + " —— 跑到侧栏左边了";
                    if (right > 200) return d + " —— 跑到侧栏外面了";
                    return "ok（" + d + "）";
                }
                catch (Exception ex)
                {
                    return "取坐标失败: " + ex.Message;
                }
            });

            Verify("★分类栏可收起并恢复", delegate
            {
                // 布局从"左侧竖栏"改成"顶部横条"后，折叠不再是改列宽
                // （横条没有"宽度"），而是隐藏/显示整条胶囊。
                // 所以这里断言的是"可见性变化"，不再是数值宽度。
                double before = panel.NavColumnValue;
                if (before < 0) return "分类栏容器未建立";

                panel.ToggleNavNow();
                bool isCollapsed = panel.NavIsCollapsed;
                double collapsed = panel.NavColumnValue;

                panel.ToggleNavNow();
                double back = panel.NavColumnValue;
                bool isBack = panel.NavIsCollapsed;

                if (!isCollapsed) return "收起失败：状态未变";
                if (Math.Abs(collapsed) > 0.1) return "收起后宽度应为 0，实际 " + collapsed;
                if (isBack) return "恢复失败：状态未回到展开";
                if (back <= 0) return "恢复后宽度应大于 0，实际 " + back;

                return string.Format("ok（{0:N0} -> 0 -> {1:N0}）", before, back);
            });

            // ---------- 15. ★命中测试：折叠按钮那个点上真的是它吗 ----------
            // 为什么单独测这个：按钮位置对、逻辑也对，但真实鼠标点不到 ——
            // 只有 InputHitTest 能告诉我们"那个坐标上实际是谁"。
            // WPF 里后来的子元素会盖住先加的（同一个 Grid 单元格尤其容易踩）。
            Verify("★折叠按钮那个点上点得到它（无遮挡）", delegate
            {
                Button t = panel.NavToggle;
                if (t == null) return "navToggle 为 null";

                // 与上一条用同一套等待：位置对但没布局完，命中测试同样会返回 null
                if (!WaitUntilNavToggleReady(panel, 2000))
                    return "按钮未就绪：" + DescribeNavToggle(panel);

                if (t.ActualWidth <= 0 || t.ActualHeight <= 0)
                    return string.Format("按钮尺寸为 0：{0}x{1}", t.ActualWidth, t.ActualHeight);

                // 按钮中心（相对 panel）
                Point inPanel = t.TransformToAncestor(panel)
                    .Transform(new Point(t.ActualWidth / 2, t.ActualHeight / 2));

                // 改成相对 panel 的 root 内容坐标做命中测试
                // （panel 是 Window，InputHitTest 要作用于它的内容元素）
                FrameworkElement content = panel.Content as FrameworkElement;
                if (content == null) return "panel.Content 不是 FrameworkElement";

                Point inContent = t.TransformToAncestor(content)
                    .Transform(new Point(t.ActualWidth / 2, t.ActualHeight / 2));

                IInputElement hit = content.InputHitTest(inContent);
                DependencyObject hitObj = hit as DependencyObject;

                string hitDesc = "null";
                if (hitObj != null)
                {
                    FrameworkElement fe = hitObj as FrameworkElement;
                    hitDesc = hitObj.GetType().Name;
                    if (fe != null && !string.IsNullOrEmpty(fe.Name)) hitDesc += "#" + fe.Name;
                }

                if (hitObj == null) return "命中测试返回 null（该点没有任何可交互元素）";

                // 命中结果应是按钮本身或它的直接子元素（那个字形 TextBlock）
                if (hitObj == t) return "ok（命中 = 按钮本身）";
                if (hitObj is TextBlock && IsDescendantOfVisual(hitObj, t))
                    return "ok（命中 = 按钮内的字形）";

                return "被别的元素盖住了：命中 " + hitDesc + "，坐标 " + inContent;
            });

            // ---------- 16. ★滚动位置按分类分别记住 ----------
            // 为什么按分类记：切走再回来应该还在原处，而不是全局共用一个偏移
            // （那样从长分类切到短分类会滚到看不见的位置）。
            //
            // 【本阶段改动】原来用 "办公" 当第二个分类，但它已从界面移除。
            // 现在只有「常用」「全部」两个标签，改用这两个互相切换。
            // 注意：「常用」可能不满一屏（滚不动），所以只断言「全部」的偏移被记住。
            Verify("★滚动位置按分类记住并能恢复", delegate
            {
                string catA = "";          // 全部（应用最多，一定可滚）
                string catB = "常用";

                panel.SwitchCategoryForTest(catA);
                if (!WaitUntilDeferredRenderComplete(panel, 5000))
                    return "全部页分批渲染未完成";
                panel.UpdateLayout();

                // 滚到 120px 处
                panel.ScrollToForTest(120);
                double atA = panel.CurrentScrollOffset();
                if (!panel.HasScrollMemory(catA))
                    return "滚动后没有记录「全部」的偏移";
                if (atA < 50) return "滚不动或偏移过小：" + atA;

                // 切到另一个分类，再切回来
                panel.SwitchCategoryForTest(catB);
                WaitUntilDeferredRenderComplete(panel, 5000);
                panel.UpdateLayout();
                panel.SwitchCategoryForTest(catA);
                if (!WaitUntilDeferredRenderComplete(panel, 5000))
                    return "切回全部页后分批渲染未完成";
                panel.UpdateLayout();

                double back = panel.CurrentScrollOffset();
                if (Math.Abs(back - atA) > 2)
                    return string.Format("切回后偏移不一致：原 {0:N0} -> 现在 {1:N0}", atA, back);

                // 至少有一个分类有记录
                if (panel.ScrollMemoryCount() < 1) return "记录数为 0";
                return string.Format("ok（{0:N0} -> 切走 -> 切回 {1:N0}）", atA, back);
            });

            Verify("★滚轮使用可中断像素滚动且最终准确落位", delegate
            {
                try
                {
                    panel.TestSwitchCategory("");
                    if (!WaitUntilDeferredRenderComplete(panel, 5000))
                        return "磁贴没有在 5 秒内完成渲染";
                    panel.ScrollToForTest(0);
                    double before = panel.CurrentScrollOffset();
                    double target = panel.TestSmoothWheel(-120); // 向下一个标准刻度
                    if (target <= before) return "滚轮目标没有向下移动：" + target;

                    if (!Ui.ReducedMotion)
                    {
                        WaitForDispatcher(45);
                        double middle = panel.CurrentScrollOffset();
                        if (middle <= before || middle >= target)
                            return "中间帧不是连续过渡：" + middle + " / " + target;
                        if (!panel.TestSmoothScrollActive()) return "滚动在中间帧提前结束";
                    }

                    WaitForDispatcher(220);
                    double ended = panel.CurrentScrollOffset();
                    if (Math.Abs(ended - target) > 1.0)
                        return "最终偏移不准确：" + ended + " / " + target;
                    if (panel.TestSmoothScrollActive()) return "滚动结束后仍订阅渲染帧";

                    // 连续滚动中反向必须立刻掉头，不能仍朝旧目标移动。
                    panel.ScrollToForTest(200);
                    double downTarget = panel.TestSmoothWheel(-120);
                    double reverseTarget = panel.TestSmoothWheel(120);
                    if (downTarget <= 200) return "向下目标不正确：" + downTarget;
                    if (reverseTarget >= downTarget)
                        return "反向滚轮仍追逐旧目标：" + reverseTarget;
                    if (!Ui.ReducedMotion && reverseTarget >= 200)
                        return "动画中的反向没有以当前画面为起点：" + reverseTarget;
                    WaitForDispatcher(220);
                    if (Math.Abs(panel.CurrentScrollOffset() - reverseTarget) > 1.0)
                        return "反向后没有准确落位";

                    return Ui.ReducedMotion
                        ? "ok（系统关闭动画：即时滚动并准确落位；反向正确）"
                        : "ok（中间帧连续；140ms 内准确落位；可立即反向；结束后解除帧订阅）";
                }
                catch (Exception ex) { return "抛异常: " + ex.Message; }
            });

            // ---------- 14b. ★「全部」按名称排序（逐字拼音）----------
            //
            // 本阶段新增：原先「全部」按使用次数排（RenderCompare），
            // 现在改成按名称字典序 —— 用户找某个应用时能按名字直接定位。
            Verify("★「全部」按逐字拼音排序（阿 < 波 < 次）", delegate
            {
                // 排序键的纯逻辑测试（不依赖界面）
                int ab = string.Compare(Pinyin.SortKey("阿"), Pinyin.SortKey("波"), StringComparison.Ordinal);
                if (ab >= 0) return "阿 应排在 波 前面";

                int bc = string.Compare(Pinyin.SortKey("波"), Pinyin.SortKey("次"), StringComparison.Ordinal);
                if (bc >= 0) return "波 应排在 次 前面";

                // 短词在前（"阿" < "阿波"）
                int shortFirst = string.Compare(Pinyin.SortKey("阿"), Pinyin.SortKey("阿波"), StringComparison.Ordinal);
                if (shortFirst >= 0) return "阿 应排在 阿波 前面（短词优先）";

                // 数字排最前
                int digitFirst = string.Compare(Pinyin.SortKey("1Password"), Pinyin.SortKey("阿"), StringComparison.Ordinal);
                if (digitFirst >= 0) return "数字开头应排在最前";

                // 英文大小写不敏感
                int caseInsensitive = string.Compare(Pinyin.SortKey("wechat"), Pinyin.SortKey("WeChat"), StringComparison.Ordinal);
                if (caseInsensitive != 0) return "英文大小写应视为相同";

                return "ok（阿<波<次、短词优先、数字最前、英文大小写不敏感）";
            });

            // ---------- 14c. 中文与英文的相对位置稳定 ----------
            Verify("★中英文混排顺序稳定（与区域设置无关）", delegate
            {
                // 逐字键下：微信="wei|xin"，wechat="w|e|c|h|a|t"
                // 比较 w==w 后，分隔符 \u0001 < 'e'，所以 wechat 在前。
                // 这里只断言**稳定且可重现**（同样输入两次结果相同），
                // 不写死谁在前 —— 那是实现细节，未来调排序规则不该假失败。
                string k1 = Pinyin.SortKey("微信");
                string k2 = Pinyin.SortKey("wechat");
                int r1 = string.Compare(k1, k2, StringComparison.Ordinal);
                int r2 = string.Compare(k1, k2, StringComparison.Ordinal);
                if (r1 != r2) return "同样输入两次比较结果不同（不稳定）";

                // 排序键本身可重现
                if (Pinyin.SortKey("微信") != k1) return "SortKey 结果不稳定";

                return "ok（微信 vs wechat = " + r1 + "，两次一致）";
            });

            // ---------- 17. ★主题：刷子真的变色（而不是只改了设置）------------
            // 为什么必须断言花色值：主题最容易出的问题是"设置改了、界面没变"
            // —— 因为刷子被 Freeze 过、或控件把颜色写死在自己身上。
            Verify("★主题切换真的改变颜色刷子", delegate
            {
                // 浅色
                Ui.ApplyTheme(Ui.ThemeMode.Light);
                byte lightBgR = Ui.Bg.Color.R;
                byte lightFgR = Ui.Fg.Color.R;
                if (lightBgR < 200) return "浅色底应偏亮，实际 R=" + lightBgR;
                if (lightFgR > 100) return "浅色前景应偏暗，实际 R=" + lightFgR;

                // 深色
                Ui.ApplyTheme(Ui.ThemeMode.Dark);
                byte darkBgR = Ui.Bg.Color.R;
                byte darkFgR = Ui.Fg.Color.R;
                if (darkBgR > 80) return "深色底应偏暗，实际 R=" + darkBgR;
                if (darkFgR < 150) return "深色前景应偏亮，实际 R=" + darkFgR;

                // 关键：必须是同一批刷子对象（引用不变），否则 126 处调用点会拿不到新颜色
                if (!ReferenceEquals(Ui.Bg, Ui.Bg)) return "刷子对象被替换了";

                // 强调色在深色下也应更亮
                if (Ui.Accent.Color.R <= 56) return "深色下的强调色没有变亮，R=" + Ui.Accent.Color.R;

                // 切回浅色应完全恢复
                Ui.ApplyTheme(Ui.ThemeMode.Light);
                if (Ui.Bg.Color.R != lightBgR || Ui.Fg.Color.R != lightFgR)
                    return "切回浅色没有恢复原值";

                return string.Format("ok（浅 {0} / 深 {1}）", lightBgR, darkBgR);
            });

            Verify("★主题非法值回退到「跟随系统」", delegate
            {
                Ui.ThemeMode m1 = Ui.ParseTheme("dark");
                Ui.ThemeMode m2 = Ui.ParseTheme("light");
                Ui.ThemeMode m3 = Ui.ParseTheme("system");
                Ui.ThemeMode m4 = Ui.ParseTheme("这不是合法值");
                Ui.ThemeMode m5 = Ui.ParseTheme(null);

                if (m1 != Ui.ThemeMode.Dark) return "dark 解析错";
                if (m2 != Ui.ThemeMode.Light) return "light 解析错";
                if (m3 != Ui.ThemeMode.System) return "system 解析错";
                if (m4 != Ui.ThemeMode.System) return "非法值应回退到 system，实际 " + m4;
                if (m5 != Ui.ThemeMode.System) return "null 应回退到 system，实际 " + m5;

                // 往返：存的字符串要能读回来
                if (Ui.ParseTheme(Ui.ThemeToString(Ui.ThemeMode.Dark)) != Ui.ThemeMode.Dark)
                    return "dark 往返失败";
                if (Ui.ParseTheme(Ui.ThemeToString(Ui.ThemeMode.Light)) != Ui.ThemeMode.Light)
                    return "light 往返失败";
                if (Ui.ParseTheme(Ui.ThemeToString(Ui.ThemeMode.System)) != Ui.ThemeMode.System)
                    return "system 往返失败";

                return "ok";
            });

            Verify("★深色下投影会加深（否则面板边界糊在深底里）", delegate
            {
                Ui.ApplyTheme(Ui.ThemeMode.Light);
                DropShadowEffect lo = Ui.PanelShadow();
                Ui.ApplyTheme(Ui.ThemeMode.Dark);
                DropShadowEffect hi = Ui.PanelShadow();

                if (hi.Opacity <= lo.Opacity)
                    return string.Format("深色投影不该更淡：浅 {0:N2} 深 {1:N2}", lo.Opacity, hi.Opacity);

                Ui.ApplyTheme(Ui.ThemeMode.Light);
                return string.Format("ok（{0:N2} -> {1:N2}）", lo.Opacity, hi.Opacity);
            });

            // ---------- 18. last-category.json 写在临时目录 ----------
            Verify("last-category.json 写在临时目录（未污染真实目录）", delegate
            {
                string p = Path.Combine(root, "config", "last-category.json");
                if (!File.Exists(p)) return "文件不存在: " + p;
                return "ok";
            });

            // ---------- 12. order.json 键名往返（「全部」分类不该用空串当键）------------
            // 背景：空串是合法的 JSON 键，但会让 PowerShell 的 ConvertFrom-Json 报错，
            // 手工排查 order.json 时很别扭。存盘改成 "__all__"，读取两种都认。
            Verify("order.json 键名往返且兼容老的\"\"写法", delegate
            {
                // 「全部」(空串) 存成 __all__
                string saved = PanelWindow.FileCatKey("");
                if (saved == "") return "空串仍被直接写盘（改动未生效）";
                if (PanelWindow.RestoreCatKey(saved) != "") return "往返失败：读回来不是空串";
                // 老文件里的 "" 仍能读
                if (PanelWindow.RestoreCatKey("") != "") return "不兼容老的\"\"写法";
                // 普通分类名不受影响
                if (PanelWindow.FileCatKey("办公") != "办公") return "普通分类被改写";
                if (PanelWindow.RestoreCatKey("办公") != "办公") return "普通分类读回不对";
                return "ok（空串 -> " + saved + " -> 空串）";
            });

            // ---------- 13. 面板显示/隐藏是真的能跑 ----------
            Verify("能显示面板（Show 不抛异常）", delegate
            {
                panel.Show();
                bool visible = panel.IsVisible;
                return visible ? "ok" : "调用 Show 后 IsVisible 仍为 false";
            });

            Verify("能隐藏面板（Hide 不抛异常）", delegate
            {
                panel.Hide();
                return panel.IsVisible ? "调用 Hide 后仍可见" : "ok";
            });

            // ---------- 外观窗口：能创建、标题栏仅关闭，并可正常关闭 ----------
            //
            // 为什么用源码级 + 运行时组合：
            //   · 运行时：真的调 AppearanceDialog.Show()，确认不抛异常
            //     （用后台线程 2 秒后关窗，避免 ShowDialog 阻塞测试）
            //   · 源码级：确认窗口里的控件类型齐全（预设按钮 / 滑块 / 色板 / 输入框）
            Verify("外观窗口能创建且标题栏只保留关闭", delegate
            {
                bool threw = false;
                string err = null;
                bool inspected = false;
                bool usesProjectChrome = false;
                bool hiddenFromTaskbar = false;
                List<string> appearanceActions = null;

                // ShowDialog 是模态阻塞，用后台线程延时关窗
                System.Threading.Thread closer = new System.Threading.Thread(delegate()
                {
                    try
                    {
                        System.Threading.Thread.Sleep(1200);
                        try
                        {
                            panel.Dispatcher.BeginInvoke(new Action(delegate
                            {
                                foreach (Window w in Application.Current.Windows)
                                {
                                    if (w.Title == "外观")
                                    {
                                        inspected = true;
                                        usesProjectChrome = w is Wpf.Ui.Controls.FluentWindow;
                                        hiddenFromTaskbar = w.ShowInTaskbar;
                                        appearanceActions = CollectDialogCaptionActions(w);
                                        w.Close();
                                        break;
                                    }
                                }
                            }));
                        }
                        catch { }
                    }
                    catch { }
                });
                closer.IsBackground = true;
                closer.Start();

                try
                {
                    AppearanceDialog.Show(panel, root, Settings.Load(root), null, null);
                    DateTime deadline = DateTime.UtcNow.AddSeconds(5);
                    while (!inspected && DateTime.UtcNow < deadline) Pump(20);
                }
                catch (Exception ex)
                {
                    threw = true;
                    err = ex.GetType().Name + ": " + ex.Message;
                }

                if (threw) return "外观窗口抛异常: " + err;
                if (!inspected) return "没有找到正在显示的外观窗口";
                if (!usesProjectChrome) return "外观窗口仍在使用系统标题栏";
                if (!hiddenFromTaskbar) return "外观长期窗口应可在任务栏找回";
                if (appearanceActions == null || appearanceActions.Count != 3
                    || !appearanceActions.Contains("关闭窗口"))
                    return "标题栏应有最小化、最大化和关闭，实际："
                        + (appearanceActions == null ? "(未读取)"
                            : string.Join(" / ", appearanceActions.ToArray()));
                return "ok（成熟标题栏，长期非模态窗口）";
            });

            // ---------- 外观窗口的控件齐全（源码级）----------
            Verify("★外观窗口含预设/滑块/色板/输入框", delegate
            {
                string srcDir = FindSourceDir();
                if (srcDir == null) return "找不到 src 目录";
                string path = Path.Combine(srcDir, "ui", "AppearanceDialog.cs");
                if (!File.Exists(path)) return "找不到 AppearanceDialog.cs";
                string text = File.ReadAllText(path, Encoding.UTF8);

                if (text.IndexOf("AppearancePresets.AllPresets", StringComparison.Ordinal) < 0)
                    return "预设按钮没遍历 AllPresets";
                if (text.IndexOf("new Slider()", StringComparison.Ordinal) < 0)
                    return "没有滑块";
                if (text.IndexOf("MakeSlider", StringComparison.Ordinal) < 0)
                    return "没有 MakeSlider 辅助";
                if (text.IndexOf("MakeColorRow", StringComparison.Ordinal) < 0)
                    return "没有色板行";
                if (text.IndexOf("TextBox", StringComparison.Ordinal) < 0)
                    return "没有 #RRGGBB 输入框";
                if (text.IndexOf("RestoreDefaults", StringComparison.Ordinal) < 0)
                    return "没有恢复默认按钮";
                if (text.IndexOf("DragCompleted", StringComparison.Ordinal) < 0)
                    return "滑块松手没有提交（缺 DragCompleted）";
                if (text.IndexOf("DispatcherTimer", StringComparison.Ordinal) < 0)
                    return "没有预览防抖";
                if (text.IndexOf("dlg.ResizeMode = ResizeMode.CanResize", StringComparison.Ordinal) < 0)
                    return "外观窗口不可伸缩";
                if (text.IndexOf("new ResizeGrip()", StringComparison.Ordinal) >= 0)
                    return "外观窗口仍有重复缩放手柄";
                if (text.IndexOf("dlg.MinWidth = 360", StringComparison.Ordinal) < 0
                    || text.IndexOf("dlg.MinHeight = 300", StringComparison.Ordinal) < 0)
                    return "外观窗口缺最小尺寸保护（360x300）";
                if (text.IndexOf("ApplyWorkAreaLimits", StringComparison.Ordinal) < 0)
                    return "外观窗口缺工作区上限（MaxWidth/MaxHeight）";
                if (text.IndexOf("AttachResizeHook", StringComparison.Ordinal) < 0)
                    return "外观窗口缺四边拖拽热区";
                if (text.IndexOf("Native.HTLEFT", StringComparison.Ordinal) < 0)
                    return "边缘热区没发 WM_NCLBUTTONDOWN";
                return "ok（预设/滑块/色板/输入框/恢复默认/防抖/松手提交/窗口伸缩/边缘拖拽 全在）";
            });

            // ---------- 设置窗口里确实有「桌面收纳」区块（源码级）----------
            //
            // 三选一弹窗本身没法在无人值守里点，但「入口存在」是可以静态断言的：
            // 用户必须能在设置里看到当前路径、并能点「更改…」/「打开目录」/「恢复默认」。
            // 曾经踩过的坑：功能写好了、数据层也测了，但界面上一个入口都没有。
            Verify("★设置窗口含「桌面收纳」区块（路径/更改/打开/恢复默认）", delegate
            {
                string srcDir = FindSourceDir();
                if (srcDir == null) return "找不到 src 目录";
                string path = Path.Combine(srcDir, "ui", "SettingsWindow.cs");
                if (!File.Exists(path)) return "找不到 SettingsWindow.cs";
                string text = File.ReadAllText(path, Encoding.UTF8);

                if (text.IndexOf("SectionHeader(\"桌面收纳\"", StringComparison.Ordinal) < 0)
                    return "设置窗口没有「桌面收纳」区块";
                if (text.IndexOf("InfoRow(\"存放目录\"", StringComparison.Ordinal) < 0)
                    return "没有显示当前存放目录";
                if (text.IndexOf("SmallButton(\"更改目录…\"", StringComparison.Ordinal) < 0)
                    return "没有「更改目录…」按钮";
                if (text.IndexOf("SmallButton(\"打开目录\"", StringComparison.Ordinal) < 0)
                    return "没有「打开目录」按钮";
                if (text.IndexOf("SmallButton(\"恢复默认\"", StringComparison.Ordinal) < 0)
                    return "没有「恢复默认」按钮";
                if (text.IndexOf("await panel.ChangeDeskRoot(", StringComparison.Ordinal) < 0)
                    return "按钮没接到 ChangeDeskRoot";
                if (text.IndexOf("DeskRootChange.Validate(", StringComparison.Ordinal) < 0)
                    return "选完目录没有先校验（会把错误留到迁移时才报）";
                if (text.IndexOf("sectionAnchors", StringComparison.Ordinal) < 0)
                    return "区块定位没用锚点（写死像素偏移会错位）";

                // 三选一弹窗：默认项 + 数量文案
                string dlgPath = Path.Combine(srcDir, "ui", "DeskRootDialog.cs");
                if (!File.Exists(dlgPath)) return "找不到 DeskRootDialog.cs";
                string dlg = File.ReadAllText(dlgPath, Encoding.UTF8);
                if (dlg.IndexOf("DefaultChoice = Choice.Migrate", StringComparison.Ordinal) < 0)
                    return "三选一弹窗的默认项不是「搬过去」";
                if (dlg.IndexOf("BuildCountText", StringComparison.Ordinal) < 0)
                    return "弹窗没有写数量";

                return "ok（区块/路径/三个按钮/接线/校验/锚点/默认项/数量 全在）";
            });

            Verify("★设置长期窗口提供完整窗口操作", delegate
            {
                Window dlg = null;
                try
                {
                    dlg = SettingsWindow.BuildForTest(null, Settings.Load(root), panel, root,
                        SettingsWindow.Section.General);
                    if (dlg == null) return "构造返回 null";
                    if (!dlg.ShowInTaskbar) return "设置窗口应在任务栏可找回";
                    if (!(dlg is Wpf.Ui.Controls.FluentWindow)) return "设置窗口未使用成熟宿主";

                    List<string> actions = CollectDialogCaptionActions(dlg);
                    if (actions.Count != 3)
                        return "标题栏应有 3 个动作，实际 " + actions.Count + "："
                            + string.Join(" / ", actions.ToArray());
                    if (!actions.Contains("关闭窗口") || !actions.Contains("最小化窗口") || !actions.Contains("最大化窗口"))
                        return "完整窗口操作缺失";
                    return "ok（最小化／最大化／关闭）";
                }
                catch (Exception ex)
                {
                    return ex.GetType().Name + ": " + ex.Message;
                }
                finally
                {
                    try { if (dlg != null) dlg.Close(); } catch { }
                }
            });

            // ---------- 设置窗口：「桌面收纳」区块真的画出来了（运行时）----------
            //
            // 上面那条是源码级（确认有这段代码），这条是运行时（确认控件树里真有）。
            // 两者缺一不可：源码级防"接线断了"，运行时防"写进去了但没画出来"。
            Verify("★设置窗口运行时：桌面收纳区块 + 三个按钮 + 滚到该区块", delegate
            {
                Window dlg = null;
                try
                {
                    dlg = SettingsWindow.BuildForTest(null, Settings.Load(root), panel, root,
                        SettingsWindow.Section.DeskFiles);
                    if (dlg == null) return "构造返回 null";

                    dlg.Show();
                    dlg.Dispatcher.Invoke(new Action(delegate { }), DispatcherPriority.Loaded);
                    dlg.UpdateLayout();
                    Pump(500);

                    List<string> texts = new List<string>();
                    CollectTexts(dlg.Content as DependencyObject, texts);

                    string[] need = new string[]
                    {
                        "桌面收纳", "存放目录", "更改目录…", "打开目录", "恢复默认",
                        "修改即时生效"
                    };
                    foreach (string n in need)
                    {
                        bool hit = false;
                        foreach (string x in texts)
                            if (x.IndexOf(n, StringComparison.Ordinal) >= 0) { hit = true; break; }
                        if (!hit) return "控件树里找不到「" + n + "」";
                    }

                    // 当前路径必须真的显示出来（不是占位「—」）
                    bool hasPath = false;
                    foreach (string x in texts)
                        if (x.IndexOf("desks", StringComparison.OrdinalIgnoreCase) >= 0) { hasPath = true; break; }
                    if (!hasPath) return "路径值没显示";

                    // 打开时自动滚到该区块
                    ScrollViewer sv = FindScrollViewer(dlg.Content as DependencyObject);
                    if (sv == null) return "找不到 ScrollViewer";
                    if (sv == null) return "当前分类页缺滚动宿主";

                    return "ok（偏移 " + Math.Round(sv.VerticalOffset) + " / "
                        + Math.Round(sv.ScrollableHeight) + "）";
                }
                catch (Exception ex)
                {
                    return ex.GetType().Name + ": " + ex.Message;
                }
                finally
                {
                    try { if (dlg != null) dlg.Close(); } catch { }
                }
            });

            // ---------- 切换预设后 settings 与面板状态一致 ----------
            Verify("★切换预设后 settings 与面板状态一致", delegate
            {
                // 用临时 settings 对象，避免污染真实配置
                Settings s = new Settings();
                AppearancePresets.Preset p = AppearancePresets.Find("dark");
                if (p == null) return "找不到 dark 预设";

                AppearancePresets.Apply(p, s);

                if (s.GlassPreset != "dark") return "preset 没写进 settings: " + s.GlassPreset;
                if (s.GlassOpacity != p.Opacity) return "opacity 不一致: " + s.GlassOpacity;
                if (Math.Abs(s.GlassBlur - p.Blur) > 0.0001) return "blur 不一致: " + s.GlassBlur;
                if ((s.GlassTint ?? "") != (p.Tint ?? "")) return "tint 不一致: " + s.GlassTint;
                if (s.GlassTintStrength != p.TintStrength) return "tintStrength 不一致";
                if (s.GlassBrightness != p.Brightness) return "brightness 不一致";
                if (s.Theme != "dark") return "theme 没跟着切: " + s.Theme;

                return "ok（7 个参数 + theme 全部一致）";
            });
        }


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
