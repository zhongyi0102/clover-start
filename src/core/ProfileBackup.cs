using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Web.Script.Serialization;

namespace Clover
{
    static partial class ProfileBackup
    {
        const string ManifestName = "归位备份.json", Pending = "profile-restore-pending.json", StatusFile = "profile-restore-result.json";
        internal const string DeskLayout = "virtual-desks.json";
        const int MaxConfig = 16 * 1024 * 1024;
        static readonly string[] ProfileFiles = { "settings.json", "order.json", "nav-tabs.json", "pinned-files.json", "app-classification.json", "category-overrides.json",
            "hidden-apps.json", "panel-versions.json", "entry-defaults.json", "portable-roots.json", "manual-apps.json", "launch-entries.json", "software-portable.json", "software-user-locations.json" };
        static readonly HashSet<string> PanelFields = new HashSet<string>(new[] { "panelShortcut", "singleClickLaunch", "commonSortMode", "commonRetentionDays", "allSortMode", "navCollapsed", "theme", "autoAppearance", "glassOpacity",
            "glassMode", "glassPreset", "glassBlur", "glassTint", "glassTintStrength", "glassBrightness", "glassDarkness", "glassAccent",
            "textContrastGuard", "lowValueMarked", "lowValueUnmarked", "collapseLowValue", "pinnedCommon", "commonDismissed",
            "activeAppRoles", "auxiliaryAppRoles", "computerAppRoles", "collapseAuxiliaryApps", "hoverReveal", "fullscreenDetect" }, StringComparer.Ordinal);
        internal static bool RestartRequested;

        internal sealed class Manifest
        {
            public int Version { get; set; }
            public string Created { get; set; }
            public Dictionary<string, string> ConfigHashes { get; set; }
            public string DeskFingerprint { get; set; }
        }

        internal sealed class Plan
        {
            internal string Folder, DeskFingerprint;
            internal readonly Dictionary<string, string> Files = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            internal bool HasSettings { get { return Files.Keys.Any(name => name != DeskLayout); } }
            internal bool HasDesks { get { return !string.IsNullOrEmpty(DeskFingerprint); } }
        }

        internal sealed class Transaction
        {
            public int Version { get; set; }
            public Dictionary<string, string> Next { get; set; }
            public Dictionary<string, string> Previous { get; set; }
            public string NewDeskRoot { get; set; }
            public string DeskFingerprint { get; set; }
            public string[] Unresolved { get; set; }
            public string Id { get; set; }
            public bool CancelRequested { get; set; }
            public bool Applied { get; set; }
        }

        static JavaScriptSerializer Serializer() { return new JavaScriptSerializer { MaxJsonLength = MaxConfig, RecursionLimit = 64 }; }
        static string Config(string baseDir, string file) { return Path.Combine(baseDir, "config", file); }
        static Dictionary<string, object> Parse(string text)
        {
            var data = Serializer().Deserialize<Dictionary<string, object>>(text);
            if (data == null) throw new IOException("设置内容不是有效的记录。");
            return data;
        }

        static string ReadText(string file, bool required = true)
        {
            try
            {
                var attr = File.GetAttributes(file);
                if ((attr & FileAttributes.Directory) != 0 || DeskStorage.SourceIssue(attr) != null
                    || FileOps.CheckPathSafety(file) != FileOps.PathSafety.Safe) throw new IOException("不支持链接、未下载文件或文件夹：" + file);
                using (var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete))
                {
                    if (stream.Length > MaxConfig) throw new IOException("设置文件过大：" + Path.GetFileName(file));
                    using (var reader = new StreamReader(stream, Encoding.UTF8, true)) return reader.ReadToEnd();
                }
            }
            catch (FileNotFoundException) { if (!required) return null; throw; }
            catch (DirectoryNotFoundException) { if (!required) return null; throw; }
        }

        static string Hash(string text)
        { using (var sha = SHA256.Create()) return Convert.ToBase64String(sha.ComputeHash(Encoding.UTF8.GetBytes(text))); }

        static void Write(string file, string content)
        {
            if (Encoding.UTF8.GetByteCount(content) > MaxConfig) throw new IOException("设置或恢复记录超过 16 MB：" + Path.GetFileName(file));
            if (FileOps.CheckPathSafety(file) != FileOps.PathSafety.Safe) throw new IOException("无法保存到此位置：" + file);
            var write = JsonIO.WriteAtomicStrict(file, content);
            if (!write.Success) throw new IOException("无法保存「" + Path.GetFileName(file) + "」：" + write.ErrorMessage);
        }

        static string ExistingFolder(string path)
        {
            string full = SoftwareInventory.LocalPath(path);
            string issue = DeskStorage.Problem(full);
            if (issue != null) throw new IOException(issue);
            return full;
        }

        static string UniqueIn(string parent, string prefix)
        { return Path.Combine(parent, prefix + "-" + DateTime.Now.ToString("yyyyMMdd-HHmmss") + "-" + Guid.NewGuid().ToString("N").Substring(0, 8)); }

        internal static string Create(string baseDir, VirtualDesks storage, string parent, bool settings, bool desks)
        {
            if (!settings && !desks) throw new IOException("请选择需要备份的内容。");
            if (desks && DeskMigrationJournal.IsPending(baseDir)) throw new IOException("收纳迁移待核对，处理完再备份收纳文件。");
            parent = ExistingFolder(parent);
            if (DeskStorage.Under(Config(baseDir, ""), parent) || storage != null && DeskStorage.Under(storage.Root, parent))
                throw new IOException("请选择归位配置和收纳目录以外的位置。");
            string final = UniqueIn(parent, "归位备份"), stage = final + ".未完成";
            string volume = DeskStorage.Volume(parent);
            VerifiedFileMove.CreateNewDirectory(stage);
            try
            {
                var manifest = new Manifest { Version = 1, Created = DateTime.UtcNow.ToString("o"), ConfigHashes = new Dictionary<string, string>() };
                if (settings)
                foreach (string name in ProfileFiles)
                {
                    string source = Config(baseDir, name);
                    string content;
                    lock (JsonIO.GateFor(source)) content = ReadText(source, false);
                    if (content == null && name != "settings.json") continue;
                    var data = Parse(content ?? "{}");
                    if (name == "settings.json") data = data.Where(pair => PanelFields.Contains(pair.Key)).ToDictionary(pair => pair.Key, pair => pair.Value);
                    AddConfig(stage, manifest, name, Serializer().Serialize(data));
                }
                if (desks)
                {
                    if (storage == null) throw new IOException("没有可用的收纳位置。");
                    string issue = DeskStorage.Problem(storage.Root, storage.VolumeId);
                    if (issue != null) throw new IOException(issue + "：" + storage.Root);
                    manifest.DeskFingerprint = VerifiedFileMove.CopyBackupTree(storage.Root, Path.Combine(stage, "收纳文件"), null,
                        () => DeskStorage.Problem(storage.Root, storage.VolumeId) ?? DeskStorage.Problem(stage, volume));
                    var layout = Parse(ReadText(Config(baseDir, DeskLayout), false) ?? "{}");
                    layout.Remove("volumeId");
                    // Paths and volume IDs of the old machine do not control the restored storage.
                    layout.Remove("root");
                    AddConfig(stage, manifest, DeskLayout, Serializer().Serialize(layout));
                }
                Write(Path.Combine(stage, ManifestName), Serializer().Serialize(manifest));
                CheckCanceled();
                DeskStorage.RequireDirectory(stage, volume);
                Directory.Move(stage, final);
                return final;
            }
            catch (Exception ex) { throw new IOException(ex.Message + "\n未完成的位置：" + stage, ex); }
        }

        static void AddConfig(string folder, Manifest manifest, string name, string content)
        {
            Write(Path.Combine(folder, "设置", name), content);
            manifest.ConfigHashes.Add(name, Hash(content));
        }

        internal static Plan Inspect(string folder)
        {
            folder = ExistingFolder(folder);
            var manifest = Serializer().Deserialize<Manifest>(ReadText(Path.Combine(folder, ManifestName)));
            if (manifest == null || manifest.Version != 1 || manifest.ConfigHashes == null || manifest.ConfigHashes.Count == 0)
                throw new IOException("找不到有效的归位备份。请选择包含「" + ManifestName + "」的文件夹。");
            var plan = new Plan { Folder = folder, DeskFingerprint = manifest.DeskFingerprint };
            foreach (var pair in manifest.ConfigHashes)
            {
                if (!KnownName(pair.Key)) throw new IOException("备份里包含不支持的设置项。");
                string text = ReadText(Path.Combine(folder, "设置", pair.Key));
                if (Hash(text) != pair.Value) throw new IOException("备份设置已变化或损坏：" + pair.Key);
                Parse(text);
                plan.Files.Add(pair.Key, text);
            }
            if (plan.HasDesks && !plan.Files.ContainsKey(DeskLayout) || !plan.HasDesks && plan.Files.ContainsKey(DeskLayout))
                throw new IOException("收纳备份清单不完整。");
            return plan;
        }

        static bool KnownName(string name)
        { return name == DeskLayout || ProfileFiles.Contains(name, StringComparer.Ordinal); }

        internal static string Queue(string baseDir, Plan plan, bool settings, bool desks, string deskParent,
            IDictionary<string, string> replacements)
        {
            if (plan == null || !settings && !desks || settings && !plan.HasSettings || desks && !plan.HasDesks) throw new IOException("请先选择要恢复的备份内容。");
            if (desks && DeskMigrationJournal.IsPending(baseDir)) throw new IOException("请先处理待核对的收纳迁移。");
            string pending = Config(baseDir, Pending);
            if (ReadText(pending, false) != null) throw new IOException("已有待恢复的备份，请先完成或取消该项恢复。");
            var job = new Transaction { Version = 1, Id = Guid.NewGuid().ToString("N"), Next = new Dictionary<string, string>(), Unresolved = new string[0] };
            if (settings) PrepareSettings(plan, job, replacements ?? new Dictionary<string, string>());
            if (desks)
            {
                string parent = ExistingFolder(deskParent);
                if (DeskStorage.Under(plan.Folder, parent) || DeskStorage.Under(Config(baseDir, ""), parent))
                    throw new IOException("请选择备份和归位配置以外的恢复位置。");
                var existing = new VirtualDesks(baseDir);
                existing.Load();
                string current = string.IsNullOrEmpty(existing.Root) ? VirtualDesks.DefaultRoot(baseDir) : existing.Root;
                if (DeskStorage.Under(current, parent)) throw new IOException("请选择现有收纳目录以外的位置。");
                var layout = Parse(plan.Files[DeskLayout]);
                string target = UniqueIn(parent, "归位收纳-已恢复");
                string volume = DeskStorage.Volume(parent), backupVolume = DeskStorage.Volume(plan.Folder);
                string source = Path.Combine(plan.Folder, "收纳文件");
                job.DeskFingerprint = VerifiedFileMove.CopyBackupTree(source, target, plan.DeskFingerprint,
                    () => DeskStorage.Problem(parent, volume) ?? DeskStorage.Problem(source, backupVolume));
                layout["root"] = target;
                layout["volumeId"] = volume;
                job.Next.Add(DeskLayout, Serializer().Serialize(layout));
                job.NewDeskRoot = target;
            }
            try
            {
                CheckCanceled();
                lock (JsonIO.GateFor(pending))
                {
                    if (ReadText(pending, false) != null) throw new IOException("已有待恢复的备份。");
                    Write(pending, Serializer().Serialize(job));
                    RecordIssue(baseDir, "已有待恢复的备份，重启归位后生效。");
                }
            }
            catch (Exception ex) { throw new IOException(ex.Message + (desks ? "\n已恢复的文件保留在：" + job.NewDeskRoot : ""), ex); }
            return job.NewDeskRoot;
        }

        internal static bool HasPending(string baseDir) { return File.Exists(Config(baseDir, Pending)); }

        internal static bool CancelQueued(string baseDir)
        {
            string pending = Config(baseDir, Pending);
            lock (JsonIO.GateFor(pending))
            {
                string raw = ReadText(pending, false);
                if (raw == null) return false;
                Transaction job;
                try { job = ParseJob(raw, pending); }
                catch (Exception)
                {
                    // A damaged record cannot drive a rollback. Preserve it for review.
                    string hold = UniqueIn(Path.GetDirectoryName(pending), "待核对的恢复记录");
                    File.Move(pending, hold + ".json");
                    RecordIssue(baseDir, "已取消待恢复项目。无法读取的记录保留在：" + hold + ".json");
                    return false;
                }
                if (job.Applied) { FinishQueued(baseDir, pending, job, SuccessMessage(baseDir, job)); return false; }
                if (job.Previous != null && OrderedNames(job).Any(name => job.Previous[name] != job.Next[name] && ReadText(Config(baseDir, name), false) == job.Next[name]))
                {
                    job.CancelRequested = true;
                    Write(pending, Serializer().Serialize(job));
                    RecordIssue(baseDir, "已安排取消恢复。重新启动归位后会还原此前已写入的设置。");
                    return true;
                }
                FinishQueued(baseDir, pending, job, CanceledMessage(job));
                return false;
            }
        }

        internal static void RecordIssue(string baseDir, string message)
        {
            try { Write(Config(baseDir, StatusFile), Serializer().Serialize(new Dictionary<string, string> { { "message", message } })); }
            catch (Exception ex) { Log.Warn("记录恢复结果失败：" + ex.Message); }
        }

        internal static string ReadStatus(string baseDir)
        {
            try
            {
                string saved = ReadText(Config(baseDir, StatusFile), false);
                string message = saved == null ? null : Convert.ToString(Parse(saved)["message"]);
                if (HasPending(baseDir) && (message == null || !(message.StartsWith("备份尚未恢复", StringComparison.Ordinal)
                    || message.StartsWith("已安排取消恢复", StringComparison.Ordinal)))) return "已有待恢复的备份，重启归位后生效。";
                return message;
            }
            catch { return "恢复记录暂不可读，请保留 config 目录核对。"; }
        }

        internal static string ApplyQueued(string baseDir)
        {
            string pending = Config(baseDir, Pending);
            var raw = ReadText(pending, false);
            if (raw == null) return null;
            var job = ParseJob(raw, pending);
            var names = OrderedNames(job);
            if (job.Applied) return FinishQueued(baseDir, pending, job, SuccessMessage(baseDir, job));
            if (job.CancelRequested)
            {
                string notRestored = job.Previous == null ? "" : Rollback(baseDir, job, names, leaveExternalChanges: true);
                if (notRestored.Length > 0) return "备份尚未恢复：取消时无法还原「" + notRestored + "」，请核对原设置副本。";
                return FinishQueued(baseDir, pending, job, CanceledMessage(job));
            }
            try { VerifyRestoreContents(baseDir, job); }
            catch (Exception ex) { return BlockedRestore(baseDir, job, names, ex.Message); }
            if (job.Previous == null)
            {
                job.Previous = new Dictionary<string, string>();
                foreach (string name in names)
                {
                    string old = ReadText(Config(baseDir, name), false);
                    job.Previous.Add(name, old);
                    if (name == "settings.json")
                    {
                        var merged = Parse(old ?? "{}");
                        var incoming = Parse(job.Next[name]);
                        string mode = Text(incoming, "glassMode");
                        foreach (string key in PanelFields)
                        {
                            // Wallpaper media belongs to this PC. Restore all portable appearance preferences.
                            if (key == "glassMode" && (mode == "custom" || mode == "we")) continue;
                            object value;
                            if (incoming.TryGetValue(key, out value)) merged[key] = value;
                            else merged.Remove(key);
                        }
                        job.Next[name] = Serializer().Serialize(merged);
                    }
                }
                Write(pending, Serializer().Serialize(job));
            }
            try
            {
                foreach (string name in names)
                {
                    EnsureExpectedConfig(baseDir, job, name);
                    Parse(job.Next[name]);
                }
                string priorFolder = PriorFolder(baseDir, job);
                foreach (string name in names)
                {
                    if (job.Previous[name] == null) continue;
                    string file = Path.Combine(priorFolder, name);
                    string prior = ReadText(file, false);
                    if (prior == null) Write(file, job.Previous[name]);
                    else if (prior != job.Previous[name]) throw new IOException("恢复前的设置副本有变化：" + file);
                }
            }
            catch (Exception ex) { return BlockedRestore(baseDir, job, names, ex.Message); }
            try
            {
                foreach (string name in names)
                    if (EnsureExpectedConfig(baseDir, job, name) != job.Next[name]) Write(Config(baseDir, name), job.Next[name]);
                if (job.NewDeskRoot != null) DeskStorage.RequireDirectory(job.NewDeskRoot, Text(Parse(job.Next[DeskLayout]), "volumeId"));
                job.Applied = true;
                Write(pending, Serializer().Serialize(job));
            }
            catch (Exception ex)
            {
                string rollback = Rollback(baseDir, job, names);
                throw new IOException(ex.Message + (rollback == "" ? "。已还原恢复前的设置。" : "\n需要手动核对：" + rollback), ex);
            }
            return FinishQueued(baseDir, pending, job, SuccessMessage(baseDir, job));
        }

        static string EnsureExpectedConfig(string baseDir, Transaction job, string name)
        {
            string current = ReadText(Config(baseDir, name), false);
            if (current != job.Previous[name] && current != job.Next[name])
                throw new IOException("恢复期间修改了「" + name + "」。请先取消待恢复项目，再从原备份重新选择。");
            return current;
        }

        static Transaction ParseJob(string raw, string pending)
        {
            var job = Serializer().Deserialize<Transaction>(raw);
            Guid transactionId;
            if (job == null || job.Version != 1 || !Guid.TryParseExact(job.Id, "N", out transactionId) || job.Next == null || job.Next.Count == 0
                || job.Next.Keys.Any(name => !KnownName(name)) || job.Previous != null && !job.Next.Keys.All(job.Previous.ContainsKey)
                || job.Next.ContainsKey(DeskLayout) != !string.IsNullOrEmpty(job.NewDeskRoot))
                throw new IOException("待恢复记录无效，请保留：" + pending);
            return job;
        }

        static string[] OrderedNames(Transaction job) { return job.Next.Keys.OrderBy(name => name == DeskLayout ? 1 : 0).ToArray(); }
        static string PriorFolder(string baseDir, Transaction job) { return Config(baseDir, Path.Combine("恢复前的设置", job.Id)); }

        static void VerifyRestoreContents(string baseDir, Transaction job)
        {
            if (string.IsNullOrEmpty(job.NewDeskRoot)) return;
            if (DeskMigrationJournal.IsPending(baseDir)) throw new IOException("请先处理收纳迁移，再重启恢复。");
            string root = ExistingFolder(job.NewDeskRoot);
            var layout = Parse(job.Next[DeskLayout]);
            if (Text(layout, "root") != root) throw new IOException("待恢复的目录记录不一致：" + root);
            DeskStorage.RequireDirectory(root, Text(layout, "volumeId"));
            if (VerifiedFileMove.BackupTreeFingerprint(root) != job.DeskFingerprint)
                throw new IOException("已经复制的收纳内容有变化，请核对原备份和「" + root + "」。");
        }

        static string BlockedRestore(string baseDir, Transaction job, IEnumerable<string> names, string message)
        {
            string problems = job.Previous == null ? "" : Rollback(baseDir, job, names, leaveExternalChanges: true);
            return "备份尚未恢复：" + message + (problems.Length == 0 ? "" : "\n恢复前的设置需手动核对：「" + problems + "」。");
        }

        static string CanceledMessage(Transaction job)
        { return "已取消待恢复项目。" + (string.IsNullOrEmpty(job.NewDeskRoot) ? "" : "\n已复制的收纳文件保留在：" + job.NewDeskRoot); }

        static string SuccessMessage(string baseDir, Transaction job)
        {
            string message = "备份已恢复。", priorFolder = PriorFolder(baseDir, job);
            if (!string.IsNullOrEmpty(job.NewDeskRoot)) message += "\n当前收纳位置：" + job.NewDeskRoot;
            if (Directory.Exists(priorFolder)) message += "\n原设置备份：" + priorFolder;
            if (job.Unresolved != null && job.Unresolved.Length > 0) message += "\n仍需核对的路径：\n" + string.Join("\n", job.Unresolved.Take(15))
                + (job.Unresolved.Length > 15 ? "\n另有 " + (job.Unresolved.Length - 15) + " 项，重新打开备份可查看。" : "");
            return message;
        }

        static string FinishQueued(string baseDir, string pending, Transaction job, string message)
        {
            Write(Config(baseDir, StatusFile), Serializer().Serialize(new Dictionary<string, string> { { "message", message } }));
            File.Delete(pending);
            return message;
        }

        static string Rollback(string baseDir, Transaction job, IEnumerable<string> names, bool leaveExternalChanges = false)
        {
            var problems = new List<string>();
            foreach (string name in names.Reverse())
            {
                string file = Config(baseDir, name);
                try
                {
                    string text = ReadText(file, false);
                    if (text == job.Previous[name]) continue;
                    if (text != job.Next[name]) { if (!leaveExternalChanges) problems.Add(name); continue; }
                    if (job.Previous[name] == null) File.Delete(file);
                    else Write(file, job.Previous[name]);
                }
                catch { problems.Add(name); }
            }
            return string.Join("、", problems);
        }
    }
}
