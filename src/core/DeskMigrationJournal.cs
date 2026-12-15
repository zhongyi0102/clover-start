using System;
using System.Collections.Generic;
using System.IO;
using System.Web.Script.Serialization;

namespace Clover
{
    /// <summary>Write-ahead migration record. Recovery never overwrites, merges, guesses
    /// same-named data or deletes either side. Only recorded content is moved back.</summary>
    internal sealed class DeskMigrationJournal
    {
        internal sealed class Entry { public string Name, Fingerprint, State; }
        public string OldRoot, NewRoot, Phase;
        public string OldVolume, NewVolume;
        public List<Entry> Entries = new List<Entry>();
        string path;
        internal static Action<string> TestStage = delegate { };
        internal static string PathOf(string baseDir) { return Path.Combine(baseDir, "config", "desk-migration.json"); }
        internal static bool IsPending(string baseDir)
        {
            try { DeskMigrationJournal journal = Load(baseDir); return journal != null && journal.Phase != "completed" && journal.Phase != "rolled-back"; }
            catch { return true; }
        }
        internal static bool CanCommit(string baseDir, string newRoot)
        {
            try
            {
                DeskMigrationJournal journal = Load(baseDir);
                if (journal == null || journal.Phase != "ready-to-commit" || !Same(newRoot, journal.NewRoot)) return false;
                journal.CheckRoots();
                foreach (Entry entry in journal.Entries)
                    if (Directory.Exists(Path.Combine(journal.OldRoot, entry.Name)) || File.Exists(Path.Combine(journal.OldRoot, entry.Name))
                        || !Matches(Path.Combine(journal.NewRoot, entry.Name), entry)) return false;
                return true;
            }
            catch { return false; }
        }
        public static DeskMigrationJournal Prepare(string baseDir, string oldRoot, string newRoot, List<string> names,
            string oldVolume = null, string newVolume = null)
        {
            string path = PathOf(baseDir);
            DeskMigrationJournal existing = Load(baseDir);
            if (existing != null && existing.Phase != "completed" && existing.Phase != "rolled-back") throw new IOException("上次目录迁移尚未核对完成，请先核对 config\\desk-migration.json 中的新旧位置");
            DeskMigrationJournal journal = new DeskMigrationJournal { path = path, OldRoot = Path.GetFullPath(oldRoot), NewRoot = Path.GetFullPath(newRoot), Phase = "moving",
                OldVolume = oldVolume ?? DeskStorage.Volume(oldRoot), NewVolume = newVolume ?? DeskStorage.Volume(newRoot) };
            journal.Validate();
            journal.CheckRoots();
            HashSet<string> unique = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string name in names)
            {
                if (!VirtualDesks.IsSafeName(name) || !unique.Add(name)) throw new IOException("迁移清单名称无效或重复");
                journal.Entries.Add(new Entry { Name = name, State = "planned", Fingerprint = VerifiedFileMove.FingerprintDirectory(Path.Combine(oldRoot, name)) });
            }
            journal.Save(); TestStage("prepared"); return journal;
        }
        public void Before(string name)
        {
            CheckRoots();
            Entries.Find(e => e.Name == name).State = "started";
            Save(); TestStage("before-move");
        }
        public void After(string name)
        {
            CheckRoots();
            Entry entry = Entries.Find(e => e.Name == name);
            if (Directory.Exists(Path.Combine(OldRoot, name)) || !Matches(Path.Combine(NewRoot, name), entry)) throw new IOException("迁移后内容或源位置不符合记录，保留两处供核对");
            entry.State = "moved"; Save(); TestStage("after-move");
        }
        public void Ready() { Phase = "ready-to-commit"; Save(); TestStage("ready"); }
        public void Commit() { Phase = "completed"; Save(); }
        public static void Complete(string baseDir, string newRoot)
        {
            DeskMigrationJournal journal = Load(baseDir);
            if (journal == null || journal.Phase != "ready-to-commit" || !Same(newRoot, journal.NewRoot)) throw new IOException("迁移记录尚未完成，不能确认新目录");
            journal.Commit();
        }
        public static string Recover(string baseDir)
        {
            DeskMigrationJournal journal;
            try { journal = Load(baseDir); }
            catch (Exception ex) { return "迁移恢复记录无法验证，未移动任何内容：" + ex.Message; }
            if (journal == null || journal.Phase == "completed" || journal.Phase == "rolled-back") return null;
            FileOperationLifetime.Scope operation = null;
            try
            {
                operation = FileOperationLifetime.Enter("核对中断迁移 " + journal.OldRoot + " ↔ " + journal.NewRoot);
                journal.CheckRoots();
                string configPath = Path.Combine(baseDir, "config", "virtual-desks.json");
                string config = File.Exists(configPath) ? File.ReadAllText(configPath) : null;
                Dictionary<string, object> data = string.IsNullOrEmpty(config) ? null : new JavaScriptSerializer().Deserialize<Dictionary<string, object>>(config);
                object root;
                if (File.Exists(configPath) && (data == null || !data.ContainsKey("root") || string.IsNullOrWhiteSpace(Convert.ToString(data["root"])))) throw new IOException("根目录配置无法确认，未移动任何内容");
                string active = data != null && data.TryGetValue("root", out root) ? Convert.ToString(root) : journal.OldRoot;
                if (Same(active, journal.NewRoot))
                {
                    foreach (Entry entry in journal.Entries)
                        if (Directory.Exists(Path.Combine(journal.OldRoot, entry.Name)) || !Matches(Path.Combine(journal.NewRoot, entry.Name), entry))
                            throw new IOException("新目录已登记，但内容与记录不符：" + entry.Name);
                    journal.Commit(); return null;
                }
                if (!Same(active, journal.OldRoot)) throw new IOException("当前根目录已改变，保留迁移记录，不自动搬动");
                journal.Phase = "rolling-back"; journal.Save();
                List<string> conflicts = new List<string>();
                foreach (Entry entry in journal.Entries)
                {
                    if (FileOperationLifetime.CancellationRequested) throw new OperationCanceledException("恢复已停止");
                    string source = Path.Combine(journal.OldRoot, entry.Name), target = Path.Combine(journal.NewRoot, entry.Name);
                    if (Matches(source, entry) && !Directory.Exists(target) && !File.Exists(target))
                    { entry.State = "retained"; journal.Save(); continue; }
                    if (entry.State != "planned" && !Directory.Exists(source) && !File.Exists(source) && Matches(target, entry))
                    {
                        // Intent is durable before rollback too; interrupted rollback can be replayed by observing both sides.
                        entry.State = "rolling-back"; journal.Save();
                        VerifiedFileMove.Result result = VerifiedFileMove.MoveDirectoryMatching(target, source, entry.Fingerprint, journal.RootIssue);
                        if (result.Ok) { entry.State = "restored"; journal.Save(); continue; }
                    }
                    conflicts.Add(entry.Name + "：" + source + " ↔ " + target);
                }
                if (conflicts.Count > 0) throw new IOException("存在冲突或未确认项目，未覆盖／删除任何冲突内容：\r\n" + string.Join("\r\n", conflicts.ToArray()));
                journal.Phase = "rolled-back"; journal.Save();
                Log.Info("已核对并恢复上次中断的目录迁移，旧根目录保持不变"); return null;
            }
            catch (Exception ex) { if (operation != null) operation.Fail(); try { Log.Warn("目录迁移恢复未完成：" + ex.Message); } catch { } return "目录迁移恢复未完成：" + ex.Message + "\r\n记录：" + journal.path; }
            finally { if (operation != null) operation.Dispose(); }
        }
        static bool Matches(string path, Entry entry)
        { try { return Directory.Exists(path) && VerifiedFileMove.FingerprintDirectory(path) == entry.Fingerprint; } catch { return false; } }
        static bool Same(string a, string b) { return string.Equals(Path.GetFullPath(a).TrimEnd('\\'), Path.GetFullPath(b).TrimEnd('\\'), StringComparison.OrdinalIgnoreCase); }
        string RootIssue() { return DeskStorage.Problem(OldRoot, OldVolume) ?? DeskStorage.Problem(NewRoot, NewVolume); }
        void CheckRoots()
        {
            string issue = RootIssue();
            if (issue != null) throw new IOException(issue + "：" + OldRoot + " ↔ " + NewRoot);
        }
        void Validate()
        {
            if (Phase != "moving" && Phase != "ready-to-commit" && Phase != "rolling-back" && Phase != "completed" && Phase != "rolled-back") throw new IOException("未知迁移阶段");
            if (!Path.IsPathRooted(OldRoot) || !Path.IsPathRooted(NewRoot) || Same(OldRoot, NewRoot)
                || OldRoot.TrimEnd('\\').Length <= 3 || NewRoot.TrimEnd('\\').Length <= 3
                || OldRoot.StartsWith(NewRoot.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase)
                || NewRoot.StartsWith(OldRoot.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase)) throw new IOException("迁移根目录不安全");
            VerifiedFileMove.ValidateAncestors(OldRoot); VerifiedFileMove.ValidateAncestors(NewRoot);
            HashSet<string> names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (Entry entry in Entries) if (entry == null || !VirtualDesks.IsSafeName(entry.Name) || !names.Add(entry.Name)
                || string.IsNullOrEmpty(entry.Fingerprint) || (entry.State != "planned" && entry.State != "started" && entry.State != "moved"
                    && entry.State != "rolling-back" && entry.State != "restored" && entry.State != "retained")) throw new IOException("迁移项目记录无效");
        }
        static DeskMigrationJournal Load(string baseDir)
        {
            string path = PathOf(baseDir); string text = File.Exists(path) ? File.ReadAllText(path) : null;
            if (string.IsNullOrEmpty(text)) { if (File.Exists(path)) throw new IOException("迁移记录损坏"); return null; }
            DeskMigrationJournal journal = new JavaScriptSerializer { MaxJsonLength = int.MaxValue }.Deserialize<DeskMigrationJournal>(text);
            if (journal == null || journal.Entries == null) throw new IOException("迁移记录无效");
            journal.path = path; journal.Validate(); return journal;
        }
        void Save()
        {
            JavaScriptSerializer serializer = new JavaScriptSerializer { MaxJsonLength = int.MaxValue };
            JsonIO.WriteResult result = JsonIO.WriteAtomicStrict(path, serializer.Serialize(this));
            if (!result.Success) throw new IOException("无法保存迁移恢复记录，停止搬运：" + result.ErrorMessage);
        }
    }
}
