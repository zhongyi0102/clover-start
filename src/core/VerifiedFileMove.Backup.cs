using System;
using System.Collections.Generic;
using System.IO;

namespace Clover
{
    public static partial class VerifiedFileMove
    {
        // Backups can contain many files. Keep one file handle open at a time; publish
        // only after a second read confirms both trees contain the copied bytes.
        internal static string CopyBackupTree(string source, string target, string expected, Func<string> locationProblem)
        {
            string src = Path.GetFullPath(source), dst = Path.GetFullPath(target);
            if (DeskStorage.Under(src, dst) || DeskStorage.Under(dst, src)) throw new IOException("备份源和目标不能互相包含。");
            string parent = Path.GetDirectoryName(dst), stage = Temp(dst);
            Action check = delegate
            {
                CheckCanceled();
                string issue = locationProblem == null ? null : locationProblem();
                if (issue != null) throw new IOException(issue);
                ValidateAncestors(parent);
            };
            bool created = false, published = false;
            string identity = null;
            try
            {
                using (var directory = Open(parent, false, true))
                {
                    check();
                    CreateNewDirectory(stage);
                    created = true;
                    identity = ReadIdentity(stage, true);
                    string copied = VisitBackupTree(src, (relative, file) =>
                    {
                        check();
                        string output = Path.Combine(stage, relative);
                        if (file == null) { if (relative.Length > 0) CreateNewDirectory(output); return; }
                        CopyLocked(file, output);
                        if ((file.Info.Attributes & 1) != 0) File.SetAttributes(output, File.GetAttributes(output) | FileAttributes.ReadOnly);
                    });
                    if (expected != null) Verify(expected, copied);
                    Verify(copied, BackupTreeFingerprint(src));
                    Verify(copied, BackupTreeFingerprint(stage));
                    Verify(identity, ReadIdentity(stage, true));
                    check();
                    Directory.Move(stage, dst);
                    published = true;
                    return copied;
                }
            }
            catch (Exception ex)
            {
                if (created && !published)
                {
                    try
                    {
                        if ((locationProblem == null || locationProblem() == null) && identity != null && ReadIdentity(stage, true) == identity)
                            CleanupTemp(stage);
                    }
                    catch { }
                    if (Directory.Exists(stage)) throw new IOException(ex.Message + "\n未完成的副本：" + stage, ex);
                }
                throw;
            }
        }

        internal static string BackupTreeFingerprint(string path) { return VisitBackupTree(path, null); }

        static string VisitBackupTree(string root, Action<string, Held> visit)
        {
            ValidateAncestors(root);
            var pending = new Stack<string>();
            var values = new List<string>();
            pending.Push("");
            while (pending.Count > 0)
            {
                CheckCanceled();
                string relative = pending.Pop(), path = Path.Combine(root, relative);
                ValidateAncestors(path);
                var attributes = File.GetAttributes(path);
                string issue = DeskStorage.SourceIssue(attributes);
                if (issue != null) throw new IOException(issue + "：" + path);
                if ((attributes & FileAttributes.Directory) != 0)
                {
                    using (var directory = Open(path, false, true))
                    {
                        CheckNamedStreams(path);
                        if (visit != null) visit(relative, null);
                        values.Add("D:" + relative);
                        foreach (string entry in Directory.EnumerateFileSystemEntries(path)) pending.Push(Relative(root, entry));
                    }
                    continue;
                }
                if (relative.Length == 0) throw new IOException("收纳位置已不再是文件夹：" + root);
                using (Held file = HoldFile(path, relative, false))
                {
                    if (visit != null) visit(relative, file);
                    values.Add("F:" + relative + ":" + file.Hash);
                }
            }
            return FingerprintValues(values);
        }
    }
}
