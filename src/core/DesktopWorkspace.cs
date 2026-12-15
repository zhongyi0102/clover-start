using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;

namespace Clover
{
    /// <summary>同一套桌面策略：文档移动，已确认的应用快捷方式回收，未知保留。</summary>
    sealed class DesktopWorkspace : IDisposable
    {
        readonly Settings settings;
        readonly Func<string> destination;
        readonly Func<string, bool> knownApplication;
        readonly Func<string, bool> recycleShortcut;
        readonly List<string> directories;
        readonly string automaticDesktop;
        readonly bool systemDesktop;
        Timer timer;
        int busy;
        int checking;
        volatile bool stopped;
        readonly Dictionary<string, string> stable = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        public Action<Result> OnCompleted;

        public sealed class Result
        {
            public DeskCollector.MoveResult Files = new DeskCollector.MoveResult();
            public List<string> Recycled = new List<string>();
            public List<string> Retained = new List<string>();
            public List<string> Reasons = new List<string>();
        }

        public DesktopWorkspace(Settings settings, Func<string> destination, Func<string, bool> knownApplication,
            Func<string, bool> recycleShortcut, List<string> directories = null, string automaticDesktop = null)
        {
            this.settings = settings;
            this.destination = destination;
            this.knownApplication = knownApplication;
            this.recycleShortcut = recycleShortcut;
            systemDesktop = directories == null;
            this.directories = directories;
            this.automaticDesktop = automaticDesktop;
        }

        public DeskCollector.ScanResult Preview(bool automatic = false)
        {
            List<string> dirs = systemDesktop ? DeskCollector.DesktopDirs() : directories;
            if (automatic)
            {
                string user = automaticDesktop ?? Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory, Environment.SpecialFolderOption.DoNotVerify);
                dirs = dirs.FindAll(d => string.Equals(d, user, StringComparison.OrdinalIgnoreCase) && !DeskStorage.IsOneDrivePath(d));
            }
            DeskCollector.ScanResult scan = DeskCollector.Scan(dirs, true);
            lock (settings)
            scan.Items.RemoveAll(c =>
            {
                bool keep = IsKept(settings, c.Path) || (c.ApplicationShortcut
                    && (DesktopKeep.IsKept(settings.DesktopKeepTargets, c.Path)
                        || knownApplication == null || !knownApplication(c.Path)));
                if (keep) scan.Skipped.Add(Path.GetFileName(c.Path));
                return keep;
            });
            return scan;
        }

        public Result Execute(List<string> paths, string dest, bool automatic = false, Func<string> destinationProblem = null)
        {
            Result result = new Result();
            if (settings.DesktopOperationsSuspended || DeskMigrationJournal.IsPending(settings.BaseDirectory)) { Retain(result, "(本次操作)", "目录迁移中或待核对，当前只读"); return result; }
            if (Interlocked.CompareExchange(ref busy, 1, 0) != 0)
            {
                result.Retained.Add("(本次操作)"); result.Reasons.Add("桌面正在处理中，请稍后重试"); return result;
            }
            FileOperationLifetime.Scope scope = null;
            try
            {
                scope = FileOperationLifetime.Enter("桌面收纳 → " + dest);
                HashSet<string> processed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (string path in paths ?? new List<string>())
                {
                    if (FileOperationLifetime.CancellationRequested || (automatic && (stopped || !settings.DesktopKeepEmptyEnabled || Settings.SafeModeActive)))
                    { Retain(result, path, "处理已停止，保留原处"); continue; }
                    try
                    {
                        if (destinationProblem != null)
                        {
                            string unavailable = destinationProblem();
                            if (unavailable != null) { Retain(result, path, unavailable + "，保留原处"); continue; }
                        }
                        if (!string.IsNullOrWhiteSpace(path) && !processed.Add(Path.GetFullPath(path))) continue;
                        if (!IsDesktopChild(path) || IsKept(settings, path) || DesktopContentRules.IsTemporary(path))
                        { Retain(result, path, "例外、临时项目或已不在桌面，保留原处"); continue; }
                        string sourceIssue = DeskStorage.SourceIssue(File.GetAttributes(path));
                        if (sourceIssue != null || (automatic && DeskStorage.IsOneDrivePath(path)))
                        { Retain(result, path, sourceIssue ?? "同步桌面只允许手动处理，保留原处"); continue; }
                        DesktopContentKind kind = DesktopContentRules.Classify(path);
                        if (kind == DesktopContentKind.Application)
                        {
                            if (!(path.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase) || path.EndsWith(".url", StringComparison.OrdinalIgnoreCase))
                                || IsTargetKept(settings, path)
                                || knownApplication == null || !knownApplication(path) || recycleShortcut == null || !recycleShortcut(path))
                                Retain(result, path, "应用入口未确认、已设例外或回收失败，保留原处");
                            else result.Recycled.Add(path);
                        }
                        else if (kind == DesktopContentKind.NonApplication)
                        {
                            DeskCollector.MoveResult moved;
                            if (Directory.Exists(path)) moved = DeskCollector.Collect(new List<string> { path }, dest, destinationProblem);
                            else
                            {
                                // 移动全过程禁止写入；允许核对复制读取和本次移动删除源。
                                using (FileStream stream = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete))
                                    moved = DeskCollector.Collect(new List<string> { path }, dest, destinationProblem);
                            }
                            result.Files.Moved.AddRange(moved.Moved);
                            result.Files.Partial.AddRange(moved.Partial);
                            result.Files.Failed.AddRange(moved.Failed);
                            result.Files.Reasons.AddRange(moved.Reasons);
                            Record(moved, "收纳");
                        }
                        else Retain(result, path, "无法确认入口身份，保留原处");
                    }
                    catch (Exception ex) { Retain(result, path, "被占用或处理失败：" + ex.Message); }
                }
            }
            catch (OperationCanceledException) { foreach (string path in paths ?? new List<string>()) Retain(result, path, "处理已停止，保留原处"); }
            catch (Exception ex) { Retain(result, "(本次操作)", ex.Message); }
            finally { if (scope != null) { if (result.Files.Failed.Count > 0 || result.Retained.Count > 0) scope.Fail(); scope.Dispose(); } Interlocked.Exchange(ref busy, 0); }
            return result;
        }

        bool IsDesktopChild(string path)
        {
            try
            {
                string parent = Path.GetDirectoryName(Path.GetFullPath(path));
                return (systemDesktop ? DeskCollector.DesktopDirs() : directories).Exists(d => string.Equals(Path.GetFullPath(d).TrimEnd('\\'), parent, StringComparison.OrdinalIgnoreCase));
            }
            catch { return false; }
        }

        static void Retain(Result r, string path, string reason)
        { r.Retained.Add(string.IsNullOrWhiteSpace(path) ? "(无效项目)" : Path.GetFileName(path)); r.Reasons.Add(reason); }

        public void Record(DeskCollector.MoveResult result, string action)
        {
            if (result == null || (!result.AnyMoved && result.Partial.Count == 0)) return;
            lock (settings)
            {
                List<DeskCollector.MoveEntry> records = new List<DeskCollector.MoveEntry>(result.Moved);
                records.AddRange(result.Partial);
                foreach (DeskCollector.MoveEntry entry in records)
                    settings.DesktopMoves.Add(new Dictionary<string, object> {
                        { "from", entry.From }, { "to", entry.To }, { "time", entry.Time }, { "action", action },
                        { "identity", entry.Identity }, { "fingerprint", entry.Fingerprint }, { "partial", entry.Partial }
                    });
                while (settings.DesktopMoves.Count > 200) settings.DesktopMoves.RemoveAt(0);
                if (!settings.SaveChecked("desktopMoves")) throw new IOException("移动结果未能保存；请核对源和目标路径，不要重复搬运");
            }
        }

        public static bool IsKept(Settings settings, string path)
        {
            if (settings == null) return false;
            lock (settings) return settings.DesktopKeepPaths.Exists(p =>
                string.Equals(DesktopKeep.NormalizeKey(p), DesktopKeep.NormalizeKey(path), StringComparison.OrdinalIgnoreCase));
        }
        static bool IsTargetKept(Settings settings, string path)
        { lock (settings) return DesktopKeep.IsKept(settings.DesktopKeepTargets, path); }

        public static void Keep(Settings settings, string path)
        { if (!KeepChecked(settings, path)) throw new IOException("保留例外未能保存，未开始搬运"); }

        public static bool KeepChecked(Settings settings, string path)
        {
            if (settings == null || string.IsNullOrWhiteSpace(path)) return false;
            lock (settings)
            {
                bool added = !IsKept(settings, path);
                if (added) settings.DesktopKeepPaths.Add(Path.GetFullPath(path));
                if (settings.SaveChecked("desktopKeepPaths")) return true;
                if (added) settings.DesktopKeepPaths.Remove(Path.GetFullPath(path));
                return false;
            }
        }

        public DeskCollector.MoveResult PutBack(List<string> paths, string desktop, Func<string> sourceProblem = null)
        {
            DeskCollector.MoveResult result = new DeskCollector.MoveResult();
            if (settings.DesktopOperationsSuspended || DeskMigrationJournal.IsPending(settings.BaseDirectory)) { result.Failed.Add("(本次操作)"); result.Reasons.Add("目录迁移中或待核对，当前只读"); return result; }
            if (Interlocked.CompareExchange(ref busy, 1, 0) != 0)
            {
                result.Failed.Add("(本次操作)"); result.Reasons.Add("桌面正在处理中，请稍后重试"); return result;
            }
            FileOperationLifetime.Scope scope = null;
            try
            {
                scope = FileOperationLifetime.Enter("放回桌面 → " + desktop);
                string volume = DeskStorage.Volume(desktop);
                Func<string> guard = () => (sourceProblem == null ? null : sourceProblem()) ?? DeskStorage.Problem(desktop, volume);
                HashSet<string> processed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (string path in paths ?? new List<string>())
                {
                    string target = null; bool addedKeep = false;
                    try
                    {
                        if (FileOperationLifetime.CancellationRequested) throw new OperationCanceledException("处理已停止，保留原处");
                        if (string.IsNullOrWhiteSpace(path)) throw new ArgumentException("无效项目路径");
                        if (!processed.Add(Path.GetFullPath(path))) continue;
                        string issue = guard();
                        if (issue != null) throw new IOException(issue);
                        if (!File.Exists(path) && !Directory.Exists(path)) throw new FileNotFoundException("项目已不存在");
                        target = DeskCollector.MakeUniqueTarget(desktop, Path.GetFileName(path), Directory.Exists(path));
                        lock (settings)
                        {
                            addedKeep = !IsKept(settings, target);
                            Keep(settings, target); // 文件发布前登记，避免自动收纳再次收走。
                        }
                        VerifiedFileMove.Result moved = VerifiedFileMove.Move(path, target, guard);
                        if (moved.TargetPublished)
                        {
                            addedKeep = false;
                            if (!moved.Ok) result.Partial.Add(new DeskCollector.MoveEntry { From = path, To = moved.Target,
                                Time = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"), Partial = true, Identity = moved.Identity, Fingerprint = moved.Fingerprint });
                        }
                        if (!moved.Ok) throw new IOException(moved.Message);
                        addedKeep = false; // 成功的保留例外必须持久保留。
                        result.Moved.Add(new DeskCollector.MoveEntry {
                            From = path, To = moved.Target, Time = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"), Identity = moved.Identity, Fingerprint = moved.Fingerprint });
                    }
                    catch (Exception ex)
                    {
                        string reason = ex.Message;
                        // 仅撤销本次新增的例外，不能移除用户原先设置的保留项。
                        if (addedKeep && target != null) lock (settings)
                        {
                            settings.DesktopKeepPaths.RemoveAll(p => string.Equals(DesktopKeep.NormalizeKey(p),
                                DesktopKeep.NormalizeKey(target), StringComparison.OrdinalIgnoreCase));
                            if (!settings.SaveChecked("desktopKeepPaths")) reason += "；失败后新增例外未能收回，请核对：" + target;
                        }
                        result.Failed.Add(string.IsNullOrWhiteSpace(path) ? "(无效项目)" : Path.GetFileName(path));
                        result.Reasons.Add(reason);
                    }
                }
                Record(result, "放回");
            }
            catch (OperationCanceledException) { foreach (string path in paths ?? new List<string>()) { result.Failed.Add(path); result.Reasons.Add("处理已停止，保留原处"); } }
            catch (Exception ex) { result.Failed.Add("(本次操作)"); result.Reasons.Add(ex.Message); }
            finally { if (scope != null) { if (result.Failed.Count > 0) scope.Fail(); scope.Dispose(); } Interlocked.Exchange(ref busy, 0); }
            return result;
        }

        static readonly HashSet<string> restoring = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        internal static VerifiedFileMove.Result RestoreMove(Settings settings, Dictionary<string, object> record, bool desktop)
        {
            string from = Value(record, "from"), to = Value(record, "to");
            VerifiedFileMove.Result result = new VerifiedFileMove.Result { Target = from };
            bool addedKeep = false;
            FileOperationLifetime.Scope scope = null;
            lock (restoring)
            {
                if (!restoring.Add(to)) { result.Message = "此项目正在还原，请勿重复操作"; return result; }
            }
            try
            {
                scope = FileOperationLifetime.Enter("还原移动 " + to + " → " + from);
                if (settings.DesktopOperationsSuspended || DeskMigrationJournal.IsPending(settings.BaseDirectory)) throw new IOException("目录迁移中或待核对，当前只读");
                if (Value(record, "partial") == "True") throw new IOException("此记录为部分完成，请手动核对两处内容");
                string identity = Value(record, "identity"), fingerprint = Value(record, "fingerprint");
                if (string.IsNullOrEmpty(identity) || string.IsNullOrEmpty(fingerprint)) throw new IOException("旧记录缺少身份或内容凭证，请手动核对");
                string directory = Path.GetDirectoryName(from);
                var storage = new VirtualDesks(settings.BaseDirectory);
                storage.Load();
                string deskRoot = string.IsNullOrEmpty(storage.Root) ? VirtualDesks.DefaultRoot(settings.BaseDirectory) : storage.Root;
                var guard = DeskStorage.Guard(directory, DeskStorage.Under(deskRoot, directory) ? storage.VolumeId : DeskStorage.Volume(directory));
                string issue = guard();
                if (issue != null) throw new IOException(issue);
                if (File.Exists(from) || Directory.Exists(from)) throw new IOException("原位置已被占用，未覆盖，也未改名移动：" + from);
                if (desktop) lock (settings)
                {
                    addedKeep = !IsKept(settings, from);
                    Keep(settings, from);
                }
                result = VerifiedFileMove.MoveMatching(to, from, identity, fingerprint, guard);
                if (result.TargetPublished) addedKeep = false;
                lock (settings)
                {
                    if (result.Ok)
                    {
                        settings.DesktopMoves.Remove(record);
                        if (!settings.SaveChecked("desktopMoves"))
                        {
                            settings.DesktopMoves.Add(record);
                            result.Message = "文件已还原，但记录保存失败；请核对两处位置，不要重复操作";
                        }
                    }
                    else if (result.TargetPublished)
                    {
                        record["partial"] = true;
                        record["restoredTo"] = from;
                        if (!settings.SaveChecked("desktopMoves")) result.Message += "；部分完成记录保存失败，请核对：" + to + " ↔ " + from;
                    }
                }
                return result;
            }
            catch (Exception ex) { result.Message = ex.Message; return result; }
            finally
            {
                if (addedKeep) lock (settings)
                {
                    settings.DesktopKeepPaths.RemoveAll(p => string.Equals(DesktopKeep.NormalizeKey(p), DesktopKeep.NormalizeKey(from), StringComparison.OrdinalIgnoreCase));
                    if (!settings.SaveChecked("desktopKeepPaths")) Log.Warn("还原失败后的例外收尾未保存：" + from);
                }
                if (scope != null) { if (!result.Ok || !string.IsNullOrEmpty(result.Message)) scope.Fail(); scope.Dispose(); }
                lock (restoring) restoring.Remove(to);
            }
        }
        static string Value(Dictionary<string, object> record, string key)
        { object value; return record != null && record.TryGetValue(key, out value) ? Convert.ToString(value) : ""; }

        public void Start()
        {
            Stop();
            lock (stable) stable.Clear();
            stopped = false;
            timer = new Timer(delegate { AutoTick(); }, null, 3000, 3000);
        }

        void AutoTick()
        {
            if (stopped || FileOperationLifetime.Stopping || settings.DesktopOperationsSuspended || !settings.DesktopKeepEmptyEnabled || Settings.SafeModeActive || Interlocked.CompareExchange(ref checking, 1, 0) != 0) return;
            try
            {
                List<string> ready = new List<string>();
                lock (stable) foreach (DeskCollector.Candidate candidate in Preview(true).Items)
                {
                    // 目录无法用单个时间戳判断内部是否写完，自动处理留给手动确认。
                    if (Directory.Exists(candidate.Path)) continue;
                    FileInfo file = new FileInfo(candidate.Path);
                    string stamp = file.Length + ":" + file.LastWriteTimeUtc.Ticks;
                    string previous;
                    if (stable.TryGetValue(candidate.Path, out previous) && previous == stamp
                        && DateTime.UtcNow - file.LastWriteTimeUtc >= TimeSpan.FromSeconds(3)) ready.Add(candidate.Path);
                    stable[candidate.Path] = stamp;
                }
                if (ready.Count == 0) return;
                string target = destination();
                if (string.IsNullOrEmpty(target)) return;
                Result result = Execute(ready, target, true, () => string.Equals(destination(), target, StringComparison.OrdinalIgnoreCase)
                    ? null : "收纳位置已变化或暂不可用");
                if (!stopped && !FileOperationLifetime.Stopping && OnCompleted != null && (result.Files.AnyMoved || result.Recycled.Count > 0)) OnCompleted(result);
            }
            catch (Exception ex) { Log.Warn("自动保持桌面空：" + ex.Message); }
            finally { Interlocked.Exchange(ref checking, 0); }
        }

        public void Stop() { stopped = true; if (timer != null) { timer.Dispose(); timer = null; } }
        public void Dispose() { Stop(); }
    }
}
