using System;
using System.Collections.Generic;
using System.IO;

namespace Clover
{
    static class PinnedFilesStoreTest
    {
        static int passed, failed;

        static void Check(bool ok, string name)
        {
            if (ok) passed++; else failed++;
            Console.WriteLine((ok ? "PASS  " : "FAIL  ") + name);
        }

        static int Main()
        {
            string root = Path.Combine(Path.GetTempPath(), "clover-pinned-files-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(root);
            try
            {
                string folderA = Path.Combine(root, "工作项目");
                string fileA = Path.Combine(root, "月度总结.docx");
                string fileB = Path.Combine(root, "工具脚本.ps1");
                Directory.CreateDirectory(folderA);
                File.WriteAllText(fileA, "demo");
                File.WriteAllText(fileB, "demo");

                PinnedFilesStore store = new PinnedFilesStore(root);
                store.Load();
                Check(store.Categories.Count == 3 && store.Categories[0] == "工作", "默认预置 3 个分类（工作/资料/工具）");
                Check(store.AddCategory("全部") != null && store.AddCategory("已收纳") != null, "禁止使用内置保留分类名");
                Check(store.AddCategory("项目") == null && store.ContainsCategory("项目"), "可新建自定义分类");
                Check(store.AddCategory("项目") != null, "拒绝重复分类名");

                Check(store.AddItem(fileA, "工作"), "固定文件返回 true");
                Check(store.AddItem(folderA, "工作"), "固定文件夹返回 true");
                Check(!store.AddItem(fileA, "项目"), "重复固定同一路径更新分类而不产生重复项");
                Check(store.Items.Count == 2 && store.CountIn("项目") == 1 && store.CountIn("工作") == 1, "去重与分类计数准确");

                Check(store.AddItem(fileB, "工具"), "可固定到其他分类");
                List<PinnedFilesStore.Item> all = store.Query("全部", "");
                Check(all.Count == 3 && all[0].IsFolder && all[0].Name == "工作项目", "查询排序文件夹优先");

                List<PinnedFilesStore.Item> py = store.Query("全部", "ydzj");
                Check(py.Count == 1 && py[0].Name == "月度总结.docx", "支持拼音首字母筛选长期文件");

                Check(store.RenameCategory("项目", "重点项目") == null, "可重命名分类");
                Check(store.CountIn("重点项目") == 1, "重命名后条目跟随迁移");

                Check(store.RemoveCategory("重点项目") == null, "可删除自定义分类");
                Check(store.Items.Count == 3 && File.Exists(fileA), "删除分类不删条目、绝不删磁盘原文件");

                Check(store.RemoveItem(fileB) && File.Exists(fileB), "从面板移除引用绝不删磁盘原文件");

                string movedFileA = Path.Combine(root, "月度总结-新版.docx");
                File.WriteAllText(movedFileA, "demo2");
                Check(store.RelinkItem(fileA, movedFileA), "支持重新定位失效条目路径");
                Check(store.Query("全部", "新版").Count == 1, "重新定位后名称与搜索同步更新");

                string missingFile = Path.Combine(root, "已删除文件.txt");
                store.AddItem(missingFile, "资料");
                Check(store.RemoveMissingIn("资料") == 1 && store.CountIn("资料") == 0, "支持批量清理当前分类失效引用");

                string oldRoot = Path.Combine(root, "old-desk");
                string newRoot = Path.Combine(root, "new-desk");
                string oldFile = Path.Combine(oldRoot, "桌面收纳", "笔记.md");
                string newFile = Path.Combine(newRoot, "桌面收纳", "笔记.md");
                Directory.CreateDirectory(Path.GetDirectoryName(oldFile));
                Directory.CreateDirectory(Path.GetDirectoryName(newFile));
                File.WriteAllText(oldFile, "old");
                File.WriteAllText(newFile, "new");
                store.AddItem(oldFile, "资料");
                Check(store.RelinkPrefix(oldRoot, newRoot) == 1 && store.Query("资料", "笔记")[0].Path == newFile,
                    "存放目录迁移后支持批量按前缀跟链");
                store.RemoveItem(newFile);

                Check(store.SetPinned(movedFileA, true), "支持置顶条目");
                Check(store.Query("全部", "")[0].Path == movedFileA, "置顶条目排在分类最前面（优先于普通文件夹）");
                Check(store.RenameDisplay(movedFileA, "季度复盘总表") && File.Exists(movedFileA), "改显示名不修改磁盘原文件");
                Check(store.Query("全部", "jdfp").Count == 1, "拼音搜索命中修改后的显示别名");

                store.ViewMode = "list";
                store.LastCategory = "工作";
                store.Save();

                PinnedFilesStore reloaded = new PinnedFilesStore(root);
                reloaded.Load();
                Check(reloaded.ViewMode == "list" && reloaded.LastCategory == "工作" && reloaded.Items.Count == 2,
                    "持久化往返保留分类、条目与视图模式");
            }
            finally
            {
                try { Directory.Delete(root, true); } catch { }
            }

            Console.WriteLine("通过 " + passed + " 项，失败 " + failed + " 项");
            return failed == 0 ? 0 : 1;
        }
    }
}
