using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;

namespace Clover
{
    /// <summary>
    /// 桌面保持无应用快捷方式：完整入口交接到面板后才移到回收站。
    ///
    /// ── 只处理 .lnk 和 .url ──
    ///
    /// 文件/文件夹快捷方式、网页链接、文档、图片和未知入口一律不碰。
    ///
    /// ── 保留名单优先 ──
    ///
    /// 名单里的快捷方式永远跳过（见 DesktopKeep）。
    ///
    /// ── 一次性的撤销豁免 ──
    ///
    /// 「撤销」把文件从回收站还原时，还原动作会触发 Created 事件，
    /// 会被再次移除 —— 所以还原前先登记一个 5 分钟的豁免（见 GrantExemption）。
    ///
    /// ── 公共桌面 ──
    ///
    /// 需要管理员权限。被拒绝时**不自动提权、不弹 UAC**，只记入待处理列表，
    /// 等用户在设置里主动点「点此处理」。
    /// </summary>
    partial class DesktopCleaner
    {
        /// <summary>事件延迟：等安装程序写完文件。</summary>
        const int DelayMs = 2500;

        /// <summary>文件被占用时的重试次数。</summary>
        const int MaxRetries = 3;

        /// <summary>重试间隔。</summary>
        const int RetryDelayMs = 500;

        /// <summary>同一文件的事件去重窗口。</summary>
        const int DedupeWindowMs = 3000;

        /// <summary>「撤销」豁免的有效期。</summary>
        const int ExemptionMs = 5 * 60 * 1000;

        /// <summary>已移除记录上限。</summary>
        const int MaxRemovedRecords = 200;

        readonly Settings settings;
        readonly string baseDir;

        readonly List<FileSystemWatcher> watchers = new List<FileSystemWatcher>();

        /// <summary>去重：路径 → 上次处理时间戳（TickCount）。</summary>
        readonly Dictionary<string, int> recent = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        /// <summary>一次性豁免：路径 → 过期时间戳。</summary>
        readonly Dictionary<string, int> exemptions = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        /// <summary>延迟处理定时器（纯 .NET，不用 WPF Dispatcher —— core 层不能引 WPF）。</summary>
        System.Threading.Timer pending;

        /// <summary>待处理的路径（等延迟到期后统一处理）。</summary>
        readonly HashSet<string> queue = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        /// <summary>移除后的回调（用于弹提示）。参数：成功的条目列表。</summary>
        public Action<List<Dictionary<string, object>>> OnRemoved;
        public Func<string, bool> EnsureApplicationEntry;

        public DesktopCleaner(string baseDir, Settings settings)
        {
            this.baseDir = baseDir;
            this.settings = settings;
        }

        // ========== 生命周期 ==========

        /// <summary>开始监听两个桌面目录。</summary>
        public void Start()
        {
            try
            {
                Stop();   // 幂等

                List<string> dirs = DesktopKeep.DesktopDirs();
                foreach (string dir in dirs)
                {
                    try
                    {
                        if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir)) continue;
                        SetupWatcher(dir);
                    }
                    catch (Exception ex)
                    {
                        // 无权限的目录直接跳过，不报错
                        try { Log.Warn("桌面监听跳过: " + dir + " -> " + ex.Message); } catch { }
                    }
                }

                if (pending == null)
                {
                    // 一次性 Timer：每次入队后 Change() 重置到期时间
                    pending = new System.Threading.Timer(OnPendingTick, null,
                        System.Threading.Timeout.Infinite, System.Threading.Timeout.Infinite);
                }
            }
            catch (Exception ex)
            {
                try { Log.Warn("启动桌面监听失败: " + ex.Message); } catch { }
            }
        }

        /// <summary>
        /// 让保留名单跟随用户的**手动删除**失效。
        ///
        /// ── 为什么需要 ──
        ///
        /// 用户自己把保留名单里的快捷方式移入回收站（或永久删除）后，
        /// 名单里的 key 就成了幽灵条目。不清理的话：
        ///   · 设置界面里一堆对不上任何文件的行
        ///   · 以后重装同一软件、桌面又出现同名快捷方式时，
        ///     会被这个幽灵 key 意外保护（用户早就删了，不该再保护）
        ///
        /// ── 调用时机 ──
        ///
        ///   · 启动补扫时（SweepOnce 开头）
        ///   · 开关打开时（OnEnabled）
        ///   · 用户在设置里点「清理失效项」（手动）
        ///
        /// 判定由 DesktopKeep.Prune 完成 —— 它只在能成功枚举桌面时才清理，
        /// 避免权限问题导致误删整个名单。
        /// </summary>
        public int PruneKeepList()
        {
            if (settings == null) return 0;
            lock (settings)
            try
            {
                if (settings == null || settings.DesktopKeepTargets == null) return 0;

                int n = DesktopKeep.Prune(settings.DesktopKeepTargets);
                if (n > 0)
                {
                    try { Log.Info("保留名单：跟随手动删除清理了 " + n + " 条"); } catch { }
                    SaveSettings();
                }
                return n;
            }
            catch (Exception ex)
            {
                try { Log.Warn("清理保留名单失败: " + ex.Message); } catch { }
                return 0;
            }
        }

        /// <summary>停止监听并释放 watcher。</summary>
        public void Stop()
        {
            try { if (pending != null) pending.Change(System.Threading.Timeout.Infinite, System.Threading.Timeout.Infinite); } catch { }

            foreach (FileSystemWatcher w in watchers)
            {
                try
                {
                    w.EnableRaisingEvents = false;
                    w.Dispose();
                }
                catch { }
            }
            watchers.Clear();
            queue.Clear();
        }

        void SetupWatcher(string dir)
        {
            FileSystemWatcher w = new FileSystemWatcher();
            w.Path = dir;
            w.IncludeSubdirectories = false;

            // ★ 不能用 "*.lnk" —— 一个 watcher 只能一个 filter，.url 会漏。
            //   收全部再自己过滤扩展名。
            w.Filter = "*.*";
            w.NotifyFilter = NotifyFilters.FileName | NotifyFilters.CreationTime
                           | NotifyFilters.LastWrite | NotifyFilters.DirectoryName;
            w.InternalBufferSize = 64 * 1024;

            w.Created += delegate(object s, FileSystemEventArgs e) { Enqueue(e.FullPath); };
            w.Renamed += delegate(object s, RenamedEventArgs e) { Enqueue(e.FullPath); };

            // 缓冲区溢出时主动补扫一次（否则会漏掉）
            w.Error += delegate
            {
                try { SweepOnce("监听缓冲区溢出"); } catch { }
            };

            w.EnableRaisingEvents = true;
            watchers.Add(w);
        }

        // ========== 事件入队 ==========

        void Enqueue(string path)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(path)) return;
                if (!IsTargetExt(path)) return;                 // 只放行 .lnk / .url
                if (IsTempFile(path)) return;                   // 程序自己的临时文件，不碰
                if (IsExempt(path)) return;                     // 撤销豁免期内不处理

                int now = Environment.TickCount;

                // 去重：同一文件短时间内多次事件只处理一次
                int last;
                if (recent.TryGetValue(path, out last))
                {
                    if (unchecked(now - last) < DedupeWindowMs) return;
                }
                recent[path] = now;

                // 清掉过期记录，避免字典无限增长
                if (recent.Count > 512) PruneRecent(now);

                lock (queue) { queue.Add(path); }

                // 延迟 2.5 秒统一处理（合并同一批事件）
                if (pending != null)
                {
                    // 重置到期时间：最后一条事件之后 DelayMs 才真正处理
                    try { pending.Change(DelayMs, System.Threading.Timeout.Infinite); } catch { }
                }
            }
            catch (Exception ex)
            {
                try { Log.Warn("桌面事件入队失败: " + ex.Message); } catch { }
            }
        }

        void PruneRecent(int now)
        {
            try
            {
                List<string> dead = new List<string>();
                foreach (KeyValuePair<string, int> kv in recent)
                    if (unchecked(now - kv.Value) > 60000) dead.Add(kv.Key);
                foreach (string k in dead) recent.Remove(k);
            }
            catch { }
        }

        void OnPendingTick(object state)
        {
            try
            {

                List<string> batch;
                lock (queue)
                {
                    batch = new List<string>(queue);
                    queue.Clear();
                }
                if (batch.Count == 0) return;

                ProcessBatch(batch);
            }
            catch (Exception ex)
            {
                try { Log.Warn("处理桌面批次失败: " + ex.Message); } catch { }
            }
        }

        // ========== 过滤与豁免 ==========

        /// <summary>
        /// 程序自己生成的临时文件 —— 一律跳过，不记入「已移除」。
        ///
        /// ── 为什么需要 ──
        ///
        /// 某些工具（包括调试时的 dsh-undo-savepoint 之类）会在桌面留下
        /// 临时 .lnk。它们不是用户的应用快捷方式，移除它们既没意义，
        /// 还会污染「已移除」列表。
        ///
        /// 判定按**文件名前缀**（不区分大小写）。
        /// </summary>
        static readonly string[] TempFilePrefixes = new string[]
        {
            "dsh-undo-savepoint",
            "~$",              // Office 临时文件
            "~",               // 通用临时前缀
            ".~",              // 隐藏临时
            "thumbs.db",       // 缩略图缓存
            "desktop.ini",     // 桌面配置
        };

        /// <summary>是不是程序自己生成的临时文件（这类不处理、不记录）。</summary>
        public static bool IsTempFile(string path)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(path)) return false;

                string name = Path.GetFileName(path) ?? "";
                if (name.Length == 0) return false;

                foreach (string pre in TempFilePrefixes)
                {
                    if (string.IsNullOrEmpty(pre)) continue;
                    if (name.StartsWith(pre, StringComparison.OrdinalIgnoreCase)) return true;
                }

                // 以 .tmp / .temp 结尾的也跳过
                string ext = (Path.GetExtension(name) ?? "").ToLowerInvariant();
                if (ext == ".tmp" || ext == ".temp") return true;

                return false;
            }
            catch { return false; }
        }

        /// <summary>只处理 .lnk / .url。</summary>
        public static bool IsTargetExt(string path)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(path)) return false;
                string ext = (Path.GetExtension(path) ?? "").ToLowerInvariant();
                return ext == ".lnk" || ext == ".url";
            }
            catch { return false; }
        }

        /// <summary>
        /// 登记一次性豁免（「撤销」还原前调用）。
        ///
        /// 还原动作会触发 Created 事件，不豁免的话会被立刻再次移除。
        /// 豁免 5 分钟后自动失效 —— 只管这一次。
        /// </summary>
        public void GrantExemption(string path)
        {
            try
            {
                if (string.IsNullOrWhiteSpace(path)) return;
                exemptions[path] = Environment.TickCount;
            }
            catch { }
        }

        bool IsExempt(string path)
        {
            try
            {
                int t;
                if (!exemptions.TryGetValue(path, out t)) return false;

                int now = Environment.TickCount;
                if (unchecked(now - t) > ExemptionMs)
                {
                    exemptions.Remove(path);   // 过期，清掉
                    return false;
                }
                return true;
            }
            catch { return false; }
        }

    }
}
