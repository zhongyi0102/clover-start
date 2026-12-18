using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Runtime.InteropServices;

namespace Clover
{
    /// <summary>
    /// FileOps 测试：重命名校验、删除走回收站、受保护目录、剪切粘贴、新建文件夹、日志。
    ///
    /// **全部用假文件系统**（FakeFs）—— 不碰真实回收站，不动真实文件。
    /// 假实现内部用内存字典模拟路径存在性，所以能测「可移动盘」「网络盘」
    /// 「跨卷」这些真实环境里不好造的场景。
    /// </summary>
    static partial class FileOpsTest
    {
        static int failed = 0;
        static int passed = 0;

        static void Check(bool cond, string name, string detail = "")
        {
            if (cond) { passed++; Console.WriteLine("PASS  " + name); }
            else
            {
                failed++;
                Console.WriteLine("FAIL  " + name + (string.IsNullOrEmpty(detail) ? "" : "  [" + detail + "]"));
            }
        }

        static void Main()
        {
            Console.WriteLine("=== FileOps 测试 ===");
            Console.WriteLine();

            FileOps.Warn = delegate(string m) { };

            TestValidateName();
            TestRenameSuccess();
            TestRenameRejections();
            TestRenameCaseOnly();
            TestRenameSourceRoot();
            TestDeleteToRecycleBin();
            TestDeleteReceipts();
            TestPreciseRestore();
            TestDeleteRemovableRejected();
            TestDeleteProtected();
            TestProtectedPrecision();
            TestCut();
            TestPaste();
            TestPasteNoOverwrite();
            TestPasteIntoItself();
            TestPasteSameVolume();
            TestNewFolder();
            TestFailureNoRetry();
            TestLogAppendAndTrim();
            TestElevation();
            TestSourceRootAndInside();
            TestStructLayout();
            TestRealFileSystem();
            TestReparsePoint();

            Console.WriteLine();
            Console.WriteLine("通过 " + passed + " / 失败 " + failed);
            Environment.Exit(failed == 0 ? 0 : 1);
        }

        static void TestPreciseRestore()
        {
            DateTime now = DateTime.UtcNow;
            RecycleReceipt recent = new RecycleReceipt { OriginalPath = @"C:\work\report.docx", MetadataPath = "$Irecent", DeletedUtcTicks = now.Ticks };
            RecycleReceipt old = new RecycleReceipt { OriginalPath = recent.OriginalPath, MetadataPath = "$Iold", DeletedUtcTicks = now.AddDays(-1).Ticks };
            RecycleReceipt other = new RecycleReceipt { OriginalPath = @"D:\other\report.docx", MetadataPath = "$Iother", DeletedUtcTicks = now.Ticks };
            Check(ReferenceEquals(RecycleReceipt.Match(recent.OriginalPath, now.AddSeconds(-1), now.AddSeconds(1),
                new[] { old, other, recent }), recent), "撤销按完整路径和本次删除时间，不匹配历史或其他来源同名项");
            Check(RecycleReceipt.Match(recent.OriginalPath, now.AddSeconds(-1), now.AddSeconds(1),
                new[] { recent, recent }) == null, "同次同路径多份回收记录不猜测最新项");
            Check(RecycleReceipt.FromRecord(new Dictionary<string, object> { { "lnkPath", recent.OriginalPath } }) == null,
                "旧删除记录缺少回收身份时安全拒绝自动恢复");
            Dictionary<string, object> record = new Dictionary<string, object> { { "lnkPath", recent.OriginalPath } };
            recent.Store(record);
            RecycleReceipt stored = RecycleReceipt.FromRecord(record);
            Check(stored != null && stored.MetadataPath == recent.MetadataPath && stored.DeletedUtcTicks == recent.DeletedUtcTicks,
                "桌面处理记录往返保留精确回收身份");
            int requests = 0;
            RecycleRestore.Result result = RecycleRestore.Execute(new List<RecycleReceipt> { recent },
                p => true, r => true, r => { requests++; return true; }, r => true, delegate { }, 1);
            Check(result.Failed == 1 && requests == 0 && result.Restored == 0, "原位置有新文件时不发出还原请求、不覆盖");
            result = RecycleRestore.Execute(new List<RecycleReceipt> { recent }, p => false, r => true,
                r => false, r => true, delegate { }, 1);
            Check(result.Failed == 1 && result.Restored == 0, "还原动词调用失败不计成功");
            result = RecycleRestore.Execute(new List<RecycleReceipt> { recent }, p => false, r => true,
                r => true, r => false, delegate { }, 1);
            Check(result.Unconfirmed == 1 && result.Restored == 0, "仅请求成功不等于实际还原");
            result = RecycleRestore.Execute(new List<RecycleReceipt> { recent, old, other, null }, p => false, r => true,
                r => r != old, r => r == recent, delegate { }, 1);
            Check(result.Restored == 1 && result.Failed == 2 && result.Unconfirmed == 1, "部分还原分别汇总成功、失败与未确认");
            Check(result.Message.Contains("已还原 1 项") && result.Message.Contains("未确认 1 项"), "部分还原反馈不误报整批成功");
            requests = 0;
            result = RecycleRestore.Execute(new List<RecycleReceipt> { recent, old }, p => false, r => true,
                r => { requests++; return true; }, r => false, delegate { }, 1, () => true);
            Check(result.Unconfirmed == 2 && requests == 0, "撤销会话超时后不再发起剩余批量请求");
            string root = Path.Combine(Path.GetTempPath(), "CloverReceipt-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(root);
            try
            {
                foreach (long version in new long[] { 1, 2 })
                {
                    string metadata = Path.Combine(root, "$Itest" + version), payload = Path.Combine(root, "$Rtest" + version);
                    using (BinaryWriter writer = new BinaryWriter(File.Create(metadata), Encoding.Unicode))
                    {
                        writer.Write(version); writer.Write(3L); writer.Write(now.ToFileTimeUtc());
                        string path = recent.OriginalPath + "\0";
                        if (version == 2) writer.Write(path.Length);
                        writer.Write(Encoding.Unicode.GetBytes(path));
                    }
                    File.WriteAllText(payload, "abc");
                    RecycleReceipt receipt = RecycleReceipt.Read(metadata);
                    Check(receipt != null && receipt.IsCurrent() && receipt.Size == 3 && receipt.OriginalPath == recent.OriginalPath,
                        "正确解析Windows回收元数据版本 " + version);
                    Check(RecycleReceipt.FromPayload(recent.OriginalPath, payload) != null,
                        "可由 IFileOperation 返回的回收站载荷建立精确凭据版本 " + version);
                    Check(RecycleReceipt.FromPayload(@"C:\work\other.docx", payload) == null,
                        "回收站载荷与原路径不一致时拒绝建立凭据版本 " + version);
                    receipt.DeletedUtcTicks--;
                    Check(!receipt.IsCurrent(), "回收身份被更改后拒绝恢复版本 " + version);
                }
                string broken = Path.Combine(root, "$Ibroken");
                File.WriteAllText(broken, "invalid");
                Check(RecycleReceipt.Read(broken) == null, "损坏回收元数据不授予恢复身份");
            }
            finally { Directory.Delete(root, true); }
        }

        // ---------- 1. 名称校验 ----------
        static void TestValidateName()
        {
            Console.WriteLine("--- 1. 名称校验 ---");

            Check(FileOps.ValidateName("正常名字.txt").Ok, "★合法名称通过");
            Check(FileOps.ValidateName("a").Ok, "单字符通过");

            Check(FileOps.ValidateName("").Status == FileOps.OpStatus.EmptyName, "★空名拒绝");
            Check(FileOps.ValidateName(null).Status == FileOps.OpStatus.EmptyName, "★null 拒绝");
            Check(FileOps.ValidateName("   ").Status == FileOps.OpStatus.EmptyName, "★纯空格拒绝");

            foreach (char c in new char[] { '\\', '/', ':', '*', '?', '"', '<', '>', '|' })
            {
                FileOps.OpResult r = FileOps.ValidateName("a" + c + "b.txt");
                Check(r.Status == FileOps.OpStatus.InvalidChars,
                    "★非法字符 '" + c + "' 拒绝", r.Status.ToString());
            }

            Check(FileOps.ValidateName("abc.").Status == FileOps.OpStatus.TrailingDotOrSpace,
                "★末尾点拒绝");
            Check(FileOps.ValidateName("abc ").Status == FileOps.OpStatus.TrailingDotOrSpace,
                "★末尾空格拒绝");

            foreach (string n in new string[] {
                "CON", "PRN", "AUX", "NUL",
                "COM1", "COM9", "LPT1", "LPT9",
                "con", "con.txt", "COM1.log" })
            {
                FileOps.OpResult r = FileOps.ValidateName(n);
                Check(r.Status == FileOps.OpStatus.ReservedName,
                    "★保留名「" + n + "」拒绝", r.Status.ToString());
            }

            Check(FileOps.ValidateName("COM0.txt").Ok, "COM0 不是保留名（允许）");
            Check(FileOps.ValidateName("CONSOLE.txt").Ok, "CONSOLE 不是保留名（允许）");

            Check(FileOps.ValidateName(new string('a', 255)).Ok, "255 字符允许");
            Check(FileOps.ValidateName(new string('a', 256)).Status == FileOps.OpStatus.NameTooLong,
                "★256 字符拒绝");

            Console.WriteLine();
        }

        // ---------- 2. 重命名成功 ----------
        static void TestRenameSuccess()
        {
            Console.WriteLine("--- 2. 重命名成功 ---");

            FakeFs fs = new FakeFs();
            fs.AddFile(@"C:\work\old.txt");
            Swap(fs);

            FileOps.OpResult r = FileOps.Rename(@"C:\work\old.txt", "new.txt", @"C:\work");
            Check(r.Ok, "★重命名成功", r.Message);
            Check(r.Path == @"C:\work\new.txt", "返回新路径", r.Path);
            Check(!fs.Exists(@"C:\work\old.txt"), "旧路径不存在");
            Check(fs.Exists(@"C:\work\new.txt"), "新路径存在");
            Check(fs.MoveCount == 1, "只调了 1 次移动", Convert.ToString(fs.MoveCount));

            // 目录重命名
            fs = new FakeFs();
            fs.AddDir(@"C:\work\olddir");
            Swap(fs);
            r = FileOps.Rename(@"C:\work\olddir", "newdir", @"C:\work");
            Check(r.Ok, "目录重命名成功", r.Message);

            Console.WriteLine();
        }

        // ---------- 3. 重命名拒绝 ----------
        static void TestRenameRejections()
        {
            Console.WriteLine("--- 3. 重命名拒绝 ---");

            FakeFs fs = new FakeFs();
            fs.AddFile(@"C:\work\a.txt");
            fs.AddFile(@"C:\work\b.txt");
            Swap(fs);

            Check(FileOps.Rename(@"C:\work\a.txt", "b.txt", @"C:\work").Status
                == FileOps.OpStatus.AlreadyExists, "★同名拒绝");
            Check(fs.Exists(@"C:\work\a.txt"), "★拒绝后原文件仍在");
            Check(fs.Exists(@"C:\work\b.txt"), "★拒绝后目标文件未被覆盖");

            // 大小写不敏感的同名
            Check(FileOps.Rename(@"C:\work\a.txt", "B.TXT", @"C:\work").Status
                == FileOps.OpStatus.AlreadyExists, "★大小写不敏感的同名也拒绝");

            Check(FileOps.Rename(@"C:\work\a.txt", "", @"C:\work").Status
                == FileOps.OpStatus.EmptyName, "空名拒绝");
            Check(FileOps.Rename(@"C:\work\a.txt", "x:y.txt", @"C:\work").Status
                == FileOps.OpStatus.InvalidChars, "非法字符拒绝");
            Check(FileOps.Rename(@"C:\work\a.txt", "CON", @"C:\work").Status
                == FileOps.OpStatus.ReservedName, "保留名拒绝");

            Check(FileOps.Rename(@"C:\work\nothere.txt", "x.txt", @"C:\work").Status
                == FileOps.OpStatus.NotFound, "不存在的路径拒绝");

            // 名称没变
            Check(FileOps.Rename(@"C:\work\a.txt", "a.txt", @"C:\work").Status
                == FileOps.OpStatus.AlreadyExists, "名称没变 → AlreadyExists");

            Console.WriteLine();
        }

        // ---------- 4. 仅大小写变化 ----------
        static void TestRenameCaseOnly()
        {
            Console.WriteLine("--- 4. 仅大小写变化 ---");

            FakeFs fs = new FakeFs();
            fs.AddFile(@"C:\work\abc.txt");
            Swap(fs);

            FileOps.OpResult r = FileOps.Rename(@"C:\work\abc.txt", "ABC.txt", @"C:\work");
            Check(r.Ok, "★仅大小写变化允许", r.Message);
            Check(fs.Exists(@"C:\work\ABC.txt"), "新名字存在", r.Path);
            // 走的是两步（临时名 → 目标名）
            Check(fs.MoveCount == 2, "★走两步移动（临时名中转）", Convert.ToString(fs.MoveCount));

            Console.WriteLine();
        }

        // ---------- 5. 来源文件夹本身不可改 ----------
        static void TestRenameSourceRoot()
        {
            Console.WriteLine("--- 5. 来源文件夹本身不可修改 ---");

            FakeFs fs = new FakeFs();
            fs.AddDir(@"D:\Projects");
            fs.AddFile(@"D:\Projects\a.txt");
            Swap(fs);

            // 对来源根本身重命名 → 拒绝
            Check(FileOps.Rename(@"D:\Projects", "Projects2", @"D:\Projects").Status
                == FileOps.OpStatus.SourceRoot, "★来源根重命名拒绝");

            // 来源根里的文件 → 允许
            Check(FileOps.Rename(@"D:\Projects\a.txt", "b.txt", @"D:\Projects").Ok,
                "★来源根里的文件可重命名");

            // 删除来源根 → 拒绝
            Check(FileOps.Delete(new List<string> { @"D:\Projects" }, @"D:\Projects", IntPtr.Zero).Status
                == FileOps.OpStatus.SourceRoot, "★来源根删除拒绝");

            // 剪切来源根 → 拒绝
            Check(FileOps.Cut(new List<string> { @"D:\Projects" }, @"D:\Projects").Status
                == FileOps.OpStatus.SourceRoot, "★来源根剪切拒绝");

            Console.WriteLine();
        }

        // ---------- 6. 删除走回收站 ----------
        static void TestDeleteToRecycleBin()
        {
            Console.WriteLine("--- 6. 删除走回收站 ---");

            FakeFs fs = new FakeFs();
            fs.AddFile(@"C:\work\a.txt");
            fs.AddFile(@"C:\work\b.txt");
            Swap(fs);

            FileOps.OpResult r = FileOps.Delete(
                new List<string> { @"C:\work\a.txt" }, @"C:\work", IntPtr.Zero);
            Check(r.Ok, "★删除成功", r.Message);
            Check(r.Count == 1, "处理 1 项", Convert.ToString(r.Count));
            Check(fs.RecycleCalls == 1, "★走了回收站接口", Convert.ToString(fs.RecycleCalls));
            Check(fs.HardDeleteCalls == 0, "★没有硬删除", Convert.ToString(fs.HardDeleteCalls));

            // 批量
            fs = new FakeFs();
            fs.AddFile(@"C:\work\a.txt");
            fs.AddFile(@"C:\work\b.txt");
            fs.AddFile(@"C:\work\c.txt");
            Swap(fs);

            r = FileOps.Delete(new List<string> {
                @"C:\work\a.txt", @"C:\work\b.txt", @"C:\work\c.txt" },
                @"C:\work", IntPtr.Zero);
            Check(r.Ok, "批量删除成功", r.Message);
            Check(r.Count == 3, "★批量 3 项", Convert.ToString(r.Count));
            Check(fs.RecycleCalls == 1, "★批量只调 1 次回收站（不是 3 次）",
                Convert.ToString(fs.RecycleCalls));

            // 空列表
            Check(FileOps.Delete(new List<string>(), @"C:\work", IntPtr.Zero).Status
                == FileOps.OpStatus.Invalid, "空列表拒绝");
            Check(FileOps.Delete(null, @"C:\work", IntPtr.Zero).Status
                == FileOps.OpStatus.Invalid, "null 拒绝");

            Console.WriteLine();
        }

        static void TestDeleteReceipts()
        {
            List<string> paths = new List<string> { @"C:\work\a.txt", @"C:\work\b.txt", @"C:\work\c.txt", @"C:\work\d.txt" };
            FileOps.OpResult result = FileOps.ReconcileDelete(paths, new List<FileOps.ItemResult>
            {
                new FileOps.ItemResult { Path = paths[0], Outcome = FileOps.ItemOutcome.Succeeded },
                new FileOps.ItemResult { Path = paths[1], Outcome = FileOps.ItemOutcome.Failed },
                new FileOps.ItemResult { Path = paths[2], Outcome = FileOps.ItemOutcome.Canceled }
            });
            Check(!result.Ok && result.Status == FileOps.OpStatus.Partial && result.Count == 1, "部分完成不显示为全成功或全失败");
            Check(result.Items.Count == 4 && result.Items[3].Outcome == FileOps.ItemOutcome.Unconfirmed, "缺少结果的项目不能认定成功");
            Check(result.Message.Contains("失败 1") && result.Message.Contains("取消 1") && result.Message.Contains("未确认 1"), "反馈区分失败、取消、未确认");
            result = FileOps.ReconcileDelete(new List<string> { paths[0] }, new List<FileOps.ItemResult>
            {
                new FileOps.ItemResult { Path = paths[0], Outcome = FileOps.ItemOutcome.Succeeded },
                new FileOps.ItemResult { Path = paths[0], Outcome = FileOps.ItemOutcome.Failed }
            });
            Check(result.Count == 0 && result.Status == FileOps.OpStatus.Unconfirmed, "矛盾逐项回执不能生成成功或撤销");
            ReceiptFs fs = new ReceiptFs();
            foreach (string path in paths) fs.AddFile(path);
            Swap(fs);
            result = FileOps.Delete(paths, @"C:\work", IntPtr.Zero);
            Check(result.Status == FileOps.OpStatus.Partial && result.Count == 1 && fs.RecycleCalls == 0,
                "生产删除入口使用逐项回执，不重复走旧批量接口");
            Check(result.Items[0].Outcome == FileOps.ItemOutcome.Succeeded
                && result.Items[1].Outcome == FileOps.ItemOutcome.Failed
                && result.Items[2].Outcome == FileOps.ItemOutcome.Canceled
                && result.Items[3].Outcome == FileOps.ItemOutcome.Unconfirmed,
                "生产删除入口保留成功、失败、取消和未确认四种结果");

            ElevatedReceiptFs elevatedFs = new ElevatedReceiptFs();
            elevatedFs.AddFile(paths[0]);
            Swap(elevatedFs);
            result = FileOps.DeleteElevated(new List<string> { paths[0] }, @"C:\work", IntPtr.Zero);
            Check(result.Ok && result.Count == 1 && elevatedFs.ElevatedCalls == 1,
                "提权删除走独立的 Shell 回收接口");
            Check(elevatedFs.RecycleCalls == 0 && elevatedFs.HardDeleteCalls == 0,
                "提权回收不走普通回收兼容层或永久删除");
            FileOps.ItemResult denied = new FileOps.ItemResult { Outcome = FileOps.ItemOutcome.Failed,
                ErrorCode = unchecked((int)0x80070005) };
            Check(FileOps.IsAccessDenied(denied), "Access Denied HRESULT 可结构化识别");
            denied.ErrorCode = unchecked((int)0x80070002);
            Check(!FileOps.IsAccessDenied(denied), "非权限 HRESULT 不触发提权");
        }

        class ReceiptFs : FakeFs, FileOps.IRecycleResults
        {
            public List<FileOps.ItemResult> RecycleWithResults(List<string> paths, IntPtr hwnd)
            {
                return new List<FileOps.ItemResult>
                {
                    new FileOps.ItemResult { Path = paths[0], Outcome = FileOps.ItemOutcome.Succeeded },
                    new FileOps.ItemResult { Path = paths[1], Outcome = FileOps.ItemOutcome.Failed },
                    new FileOps.ItemResult { Path = paths[2], Outcome = FileOps.ItemOutcome.Canceled }
                };
            }
        }

        class ElevatedReceiptFs : FakeFs, FileOps.IElevatedRecycleResults
        {
            public int ElevatedCalls;
            public List<FileOps.ItemResult> RecycleElevatedWithResults(List<string> paths, IntPtr hwnd)
            {
                ElevatedCalls++;
                return paths.ConvertAll(path => new FileOps.ItemResult
                {
                    Path = path,
                    Outcome = FileOps.ItemOutcome.Succeeded
                });
            }
        }

        // ---------- 7. 可移动盘拒绝删除 ----------
        static void TestDeleteRemovableRejected()
        {
            Console.WriteLine("--- 7. 可移动盘 / 网络盘拒绝删除 ---");

            FakeFs fs = new FakeFs();
            fs.AddFile(@"E:\usb\a.txt");
            fs.SetDriveType(@"E:\", DriveType.Removable);
            Swap(fs);

            FileOps.OpResult r = FileOps.Delete(
                new List<string> { @"E:\usb\a.txt" }, @"E:\usb", IntPtr.Zero);
            Check(r.Status == FileOps.OpStatus.NoRecycleBin, "★可移动盘拒绝删除",
                r.Status.ToString());
            Check(r.Message.IndexOf("回收站") >= 0, "★提示提到回收站", r.Message);
            Check(fs.RecycleCalls == 0, "没有调用回收站");
            Check(fs.Exists(@"E:\usb\a.txt"), "★文件仍在");

            // 网络盘
            fs = new FakeFs();
            fs.AddFile(@"Z:\share\a.txt");
            fs.SetDriveType(@"Z:\", DriveType.Network);
            Swap(fs);

            r = FileOps.Delete(new List<string> { @"Z:\share\a.txt" }, @"Z:\share", IntPtr.Zero);
            Check(r.Status == FileOps.OpStatus.NoRecycleBin, "★网络盘拒绝删除");

            Console.WriteLine();
        }

        // ---------- 8. 受保护目录拒绝 ----------
        static void TestDeleteProtected()
        {
            Console.WriteLine("--- 8. 受保护目录拒绝 ---");

            string win = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
            if (string.IsNullOrEmpty(win)) { Console.WriteLine("  (跳过：读不到 Windows 目录)"); Console.WriteLine(); return; }

            FakeFs fs = new FakeFs();
            string target = Path.Combine(win, "System32", "test.dll");
            fs.AddFile(target);
            Swap(fs);

            FileOps.OpResult r = FileOps.Delete(
                new List<string> { target }, Path.Combine(win, "System32"), IntPtr.Zero);
            Check(r.Status == FileOps.OpStatus.Protected, "★Windows 下的文件拒绝删除",
                r.Status.ToString());

            r = FileOps.Rename(target, "test2.dll", Path.Combine(win, "System32"));
            Check(r.Status == FileOps.OpStatus.Protected, "★Windows 下的文件拒绝重命名");

            Console.WriteLine();
        }

        // ---------- 9. 受保护判定精确性 ----------
        static void TestProtectedPrecision()
        {
            Console.WriteLine("--- 9. 受保护判定精确性（不误伤用户文件夹）---");

            string profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            if (!string.IsNullOrEmpty(profile))
            {
                Check(FileOps.IsProtected(profile), "★用户文件夹根受保护");

                // 其下子目录不受保护
                Check(!FileOps.IsProtected(Path.Combine(profile, "Desktop")),
                    "★用户 Desktop 不受保护（可修改）");
                Check(!FileOps.IsProtected(Path.Combine(profile, "Documents")),
                    "★用户 Documents 不受保护（可修改）");
                Check(!FileOps.IsProtected(Path.Combine(profile, "Projects")),
                    "★用户 Projects 不受保护");
                Check(!FileOps.IsProtected(Path.Combine(profile, "Desktop", "sub")),
                    "用户 Desktop 的子目录也不受保护");
            }

            // 驱动器根：精确匹配
            Check(FileOps.IsProtected(@"C:\"), "★C:\\ 受保护");
            Check(FileOps.IsProtected(@"C:"), "★C: 受保护");
            Check(!FileOps.IsProtected(@"C:\Users"), "★C:\\Users 不受保护（不是根）");
            Check(!FileOps.IsProtected(@"C:\Temp"), "C:\\Temp 不受保护");

            // 系统目录：整棵树
            string win = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
            if (!string.IsNullOrEmpty(win))
            {
                Check(FileOps.IsProtected(win), "★Windows 根受保护");
                Check(FileOps.IsProtected(Path.Combine(win, "System32")),
                    "★Windows\\System32 受保护");
                Check(FileOps.IsProtected(Path.Combine(win, "System32", "drivers")),
                    "★深层子目录也受保护");
            }

            string pf = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
            if (!string.IsNullOrEmpty(pf))
            {
                Check(FileOps.IsProtected(pf), "★Program Files 受保护");
                Check(FileOps.IsProtected(Path.Combine(pf, "SomeApp")),
                    "★Program Files 子目录受保护");
            }

            // 前缀匹配不得误伤：C:\WindowsApps 不是 C:\Windows
            if (!string.IsNullOrEmpty(win))
            {
                Check(!FileOps.IsProtected(win + "Apps"),
                    "★前缀相似但不同名 → 不受保护（C:\\WindowsApps）");
            }

            Console.WriteLine();
        }

        // ---------- 10. 剪切 ----------
        static void TestCut()
        {
            Console.WriteLine("--- 10. 剪切 ---");

            FakeFs fs = new FakeFs();
            fs.AddFile(@"C:\work\a.txt");
            fs.AddFile(@"C:\work\b.txt");
            Swap(fs);

            FileOps.OpResult r = FileOps.Cut(
                new List<string> { @"C:\work\a.txt", @"C:\work\b.txt" }, @"C:\work");
            Check(r.Ok, "★剪切成功", r.Message);
            Check(r.Count == 2, "2 项", Convert.ToString(r.Count));
            Check(fs.MoveCount == 0, "★剪切不移动任何文件（只放剪贴板）",
                Convert.ToString(fs.MoveCount));
            Check(fs.Exists(@"C:\work\a.txt"), "★文件仍在原位");

            Check(FileOps.Cut(new List<string>(), @"C:\work").Status
                == FileOps.OpStatus.Invalid, "空列表拒绝");
            Check(FileOps.Cut(new List<string> { @"C:\work\nothere" }, @"C:\work").Status
                == FileOps.OpStatus.NotFound, "不存在的路径拒绝");

            Console.WriteLine();
        }

        // ---------- 11. 粘贴 ----------
        static void TestPaste()
        {
            Console.WriteLine("--- 11. 粘贴 ---");

            FakeFs fs = new FakeFs();
            fs.AddFile(@"C:\work\a.txt");
            fs.AddDir(@"C:\dest");
            Swap(fs);

            FileOps.OpResult r = FileOps.Paste(
                new List<string> { @"C:\work\a.txt" }, @"C:\dest", IntPtr.Zero);
            Check(r.Ok, "★粘贴成功", r.Message);
            Check(r.Count == 1, "1 项", Convert.ToString(r.Count));
            Check(fs.Exists(@"C:\dest\a.txt"), "★目标位置有文件");
            Check(!fs.Exists(@"C:\work\a.txt"), "★源文件已移走");

            // 目标不存在
            Check(FileOps.Paste(new List<string> { @"C:\work\a.txt" }, @"C:\nodest", IntPtr.Zero).Status
                == FileOps.OpStatus.NotFound, "目标不存在拒绝");

            // 空列表
            Check(FileOps.Paste(new List<string>(), @"C:\dest", IntPtr.Zero).Status
                == FileOps.OpStatus.Invalid, "空列表拒绝");

            Console.WriteLine();
        }

        // ---------- 12. 粘贴不覆盖 ----------
        static void TestPasteNoOverwrite()
        {
            Console.WriteLine("--- 12. 粘贴不覆盖 ---");

            FakeFs fs = new FakeFs();
            fs.AddFile(@"C:\work\a.txt", "SRC");
            fs.AddDir(@"C:\dest");
            fs.AddFile(@"C:\dest\a.txt", "EXISTING");
            Swap(fs);

            FileOps.OpResult r = FileOps.Paste(
                new List<string> { @"C:\work\a.txt" }, @"C:\dest", IntPtr.Zero);
            Check(r.Status == FileOps.OpStatus.AlreadyExists, "★目标已存在拒绝粘贴",
                r.Status.ToString());
            Check(fs.MoveCount == 0, "★没有执行任何移动");
            Check(fs.Exists(@"C:\work\a.txt"), "★源文件仍在");
            Check(fs.GetContent(@"C:\dest\a.txt") == "EXISTING", "★目标文件内容未被覆盖");

            Console.WriteLine();
        }

        // ---------- 13. 禁止粘贴到自身子目录 ----------
        static void TestPasteIntoItself()
        {
            Console.WriteLine("--- 13. 禁止粘贴到自身子目录 ---");

            FakeFs fs = new FakeFs();
            fs.AddDir(@"C:\work\proj");
            fs.AddDir(@"C:\work\proj\sub");
            Swap(fs);

            FileOps.OpResult r = FileOps.Paste(
                new List<string> { @"C:\work\proj" }, @"C:\work\proj\sub", IntPtr.Zero);
            Check(r.Status == FileOps.OpStatus.IntoItself, "★粘贴到自身子目录拒绝",
                r.Status.ToString());
            Check(fs.MoveCount == 0, "没有执行移动");

            // 粘贴到自己的父目录（同一位置）→ AlreadyExists
            r = FileOps.Paste(new List<string> { @"C:\work\proj" }, @"C:\work", IntPtr.Zero);
            Check(r.Status == FileOps.OpStatus.AlreadyExists, "★粘贴到原位置拒绝",
                r.Status.ToString());

            Console.WriteLine();
        }

        // ---------- 14. 同卷 vs 跨卷 ----------
        static void TestPasteSameVolume()
        {
            Console.WriteLine("--- 14. 同卷 / 跨卷 ---");

            // 同卷
            FakeFs fs = new FakeFs();
            fs.AddFile(@"C:\work\a.txt");
            fs.AddDir(@"C:\dest");
            Swap(fs);

            FileOps.Paste(new List<string> { @"C:\work\a.txt" }, @"C:\dest", IntPtr.Zero);
            Check(fs.SameVolumeMoveCount == 1, "★同卷走 MoveWithinVolume",
                Convert.ToString(fs.SameVolumeMoveCount));
            Check(fs.CrossVolumeMoveCount == 0, "同卷不走跨卷接口");

            // 跨卷
            fs = new FakeFs();
            fs.AddFile(@"C:\work\a.txt");
            fs.AddDir(@"D:\dest");
            Swap(fs);

            FileOps.Paste(new List<string> { @"C:\work\a.txt" }, @"D:\dest", IntPtr.Zero);
            Check(fs.CrossVolumeMoveCount == 1, "★跨卷走 MoveAcrossVolume（系统文件操作）",
                Convert.ToString(fs.CrossVolumeMoveCount));
            Check(fs.SameVolumeMoveCount == 0, "跨卷不走同卷接口");
            Check(fs.CopyCalls == 0, "★不自己复制再删除", Convert.ToString(fs.CopyCalls));

            Console.WriteLine();
        }

        // ---------- 15. 新建文件夹 ----------
        static void TestNewFolder()
        {
            Console.WriteLine("--- 15. 新建文件夹 ---");

            FakeFs fs = new FakeFs();
            fs.AddDir(@"C:\work");
            Swap(fs);

            FileOps.OpResult r = FileOps.NewFolder(@"C:\work");
            Check(r.Ok, "★新建成功", r.Message);
            Check(r.Path == @"C:\work\新建文件夹", "默认名「新建文件夹」", r.Path);
            Check(fs.Exists(@"C:\work\新建文件夹"), "目录已创建");

            // 重名加序号
            r = FileOps.NewFolder(@"C:\work");
            Check(r.Path == @"C:\work\新建文件夹 (2)", "★重名加 (2)", r.Path);

            r = FileOps.NewFolder(@"C:\work");
            Check(r.Path == @"C:\work\新建文件夹 (3)", "★再重名加 (3)", r.Path);

            // 目标不存在
            Check(FileOps.NewFolder(@"C:\nodest").Status == FileOps.OpStatus.NotFound,
                "目标不存在拒绝");

            // 受保护
            string win = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
            if (!string.IsNullOrEmpty(win))
            {
                Check(FileOps.NewFolder(win).Status == FileOps.OpStatus.Protected,
                    "★受保护目录拒绝新建");
            }

            Console.WriteLine();
        }

        // ---------- 16. 失败不重试且不删原文件 ----------
        static void TestFailureNoRetry()
        {
            Console.WriteLine("--- 16. 失败不重试、不删原文件 ---");

            FakeFs fs = new FakeFs();
            fs.AddFile(@"C:\work\a.txt");
            fs.FailMoves = true;   // 所有移动都失败
            Swap(fs);

            FileOps.OpResult r = FileOps.Rename(@"C:\work\a.txt", "b.txt", @"C:\work");
            Check(!r.Ok, "★失败时返回失败", r.Status.ToString());
            Check(fs.MoveAttempts == 1, "★只尝试 1 次（不重试）",
                Convert.ToString(fs.MoveAttempts));
            Check(fs.Exists(@"C:\work\a.txt"), "★原文件仍在（没被删）");
            Check(!fs.Exists(@"C:\work\b.txt"), "目标未创建");

            // 删除失败
            fs = new FakeFs();
            fs.AddFile(@"C:\work\a.txt");
            fs.FailRecycle = true;
            Swap(fs);

            r = FileOps.Delete(new List<string> { @"C:\work\a.txt" }, @"C:\work", IntPtr.Zero);
            Check(!r.Ok, "★删除失败返回失败");
            Check(fs.RecycleCalls == 1, "★回收站只调 1 次（不重试）",
                Convert.ToString(fs.RecycleCalls));
            Check(fs.Exists(@"C:\work\a.txt"), "★原文件仍在");

            Console.WriteLine();
        }

        // ---------- 17. 日志追加与裁剪 ----------
        static void TestLogAppendAndTrim()
        {
            Console.WriteLine("--- 17. 日志追加与裁剪 ---");

            string root = NewRoot();
            try
            {
                FileOps.Init(root);

                FakeFs fs = new FakeFs();
                fs.AddFile(@"C:\work\a.txt");
                Swap(fs);

                // 做几次操作
                for (int i = 0; i < 5; i++)
                {
                    fs.AddFile(@"C:\work\f" + i + ".txt");
                    FileOps.Rename(@"C:\work\f" + i + ".txt", "g" + i + ".txt", @"C:\work");
                }

                int n = FileOps.LogCount();
                Check(n >= 5, "★日志已追加（" + n + " 条）", Convert.ToString(n));

                string logFile = Path.Combine(root, "config", "file-ops-log.json");
                Check(File.Exists(logFile), "日志文件已创建");

                string json = File.ReadAllText(logFile, Encoding.UTF8);
                Check(json.IndexOf("\"ops\"", StringComparison.Ordinal) >= 0, "有 ops 数组");
                Check(json.IndexOf("\"time\"", StringComparison.Ordinal) >= 0, "记录含时间");
                Check(json.IndexOf("\"op\"", StringComparison.Ordinal) >= 0, "记录含操作");
                Check(json.IndexOf("\"path\"", StringComparison.Ordinal) >= 0, "记录含路径");
                Check(json.IndexOf("\"result\"", StringComparison.Ordinal) >= 0, "记录含结果");

                // 裁剪：写超过上限的条目
                FileOps.Init(root);
                // 直接构造 1000+ 条日志
                StringBuilder sb = new StringBuilder();
                sb.Append("{\"ops\":[");
                for (int i = 0; i < FileOps.MaxLogEntries + 50; i++)
                {
                    if (i > 0) sb.Append(",");
                    sb.Append("{\"time\":\"2026-01-01 00:00:00\",\"op\":\"test\",\"path\":\"p");
                    sb.Append(i);
                    sb.Append("\",\"result\":\"ok\"}");
                }
                sb.Append("]}");
                File.WriteAllText(logFile, sb.ToString(), new UTF8Encoding(false));

                Check(FileOps.LogCount() == FileOps.MaxLogEntries + 50,
                    "构造了 " + (FileOps.MaxLogEntries + 50) + " 条",
                    Convert.ToString(FileOps.LogCount()));

                // 再写一条 → 应裁到 1000
                fs.AddFile(@"C:\work\z.txt");
                FileOps.Rename(@"C:\work\z.txt", "z2.txt", @"C:\work");

                int after = FileOps.LogCount();
                Check(after == FileOps.MaxLogEntries,
                    "★超过 " + FileOps.MaxLogEntries + " 条自动裁剪到上限",
                    Convert.ToString(after));

                // 裁剪的是最旧的：最后一条应该是新写的
                string afterJson = File.ReadAllText(logFile, Encoding.UTF8);
                Check(afterJson.IndexOf("\"op\":\"rename\"", StringComparison.Ordinal) >= 0,
                    "★最新的记录保留");
                Check(afterJson.IndexOf("\"p0\"", StringComparison.Ordinal) < 0,
                    "★最旧的记录被裁掉");
            }
            finally { Clean(root); }

            // 日志写失败不影响操作
            FileOps.Init(@"Z:\definitely-not-writable-xyz");
            FakeFs fs2 = new FakeFs();
            fs2.AddFile(@"C:\work\q.txt");
            Swap(fs2);
            FileOps.OpResult r = FileOps.Rename(@"C:\work\q.txt", "q2.txt", @"C:\work");
            Check(r.Ok, "★日志写失败时操作仍成功", r.Message);

            Console.WriteLine();
        }

        // ---------- 22. 提权（Elevation）----------
        static void TestElevation()
        {
            Console.WriteLine("--- 22. 提权工具 ---");

            // ---- IsAccessDenied ----
            Check(Elevation.IsAccessDenied(new UnauthorizedAccessException()),
                "★UnauthorizedAccessException → 权限不足");
            Check(Elevation.IsAccessDenied(
                new System.ComponentModel.Win32Exception(5)),
                "★Win32Exception(5=拒绝访问) → 权限不足");
            Check(Elevation.IsAccessDenied(
                new System.ComponentModel.Win32Exception(1314)),
                "★Win32Exception(1314=权限未持有) → 权限不足");
            Check(!Elevation.IsAccessDenied(
                new System.ComponentModel.Win32Exception(2)),
                "Win32Exception(2=文件不存在) → 不是权限问题");
            Check(!Elevation.IsAccessDenied(new InvalidOperationException()),
                "InvalidOperationException → 不是权限问题");
            Check(!Elevation.IsAccessDenied(null), "null → false");

            // 内层异常
            Check(Elevation.IsAccessDenied(
                new Exception("outer", new UnauthorizedAccessException())),
                "★内层是 UnauthorizedAccessException → 权限不足");

            // ---- IsUserCancelled ----
            Check(Elevation.IsUserCancelled(
                new System.ComponentModel.Win32Exception(1223)),
                "★Win32Exception(1223=UAC取消) → 用户取消");
            Check(!Elevation.IsUserCancelled(
                new System.ComponentModel.Win32Exception(5)),
                "Win32Exception(5) → 不是用户取消");
            Check(!Elevation.IsUserCancelled(new Exception("x")),
                "普通异常 → 不是用户取消");

            // ---- RunAs 对不存在的路径返回 false（不抛）----
            bool threw = false;
            bool r1 = false;
            try { r1 = Elevation.RunAs(@"Z:\no-such-app-xyz.exe", null); }
            catch { threw = true; }
            Check(!threw, "★RunAs 不存在路径不抛异常");
            Check(!r1, "★RunAs 不存在路径返回 false");

            Console.WriteLine();
        }


    }
}
