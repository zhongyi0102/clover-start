using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace Clover
{
    partial class PanelWindow
    {
        // 分类右键菜单（重命名 / 上移 / 下移）已随分类系统下线移除。
        // 界面只剩「常用」「全部」两个虚拟标签，它们不提供改名/排序。
        // Categories.cs 因此失去全部调用方，已一并删除。

        void OnSearchChanged()
        {
            // 程序自己清空搜索框时不重建（打开面板的场景）
            if (searchSuppress) return;
            if (searchHint != null)
                searchHint.Visibility = searchBox.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;

            // 桌面收纳已载入时只切现有图标的 Visibility，不重新列目录、清选择或写坐标。
            if (IsDeskTab(current) && deskView != null)
            {
                deskView.ApplyFilter(searchBox.Text);
                if (pinnedFilesView != null) pinnedFilesView.ApplyFilter(searchBox.Text);
                UpdateDeskFooter();
                return;
            }
            if (current == SoftwareCategory)
            {
                if (softwareView != null && !softwareView.Busy) softwareView.SetQuery(searchBox.Text);
                return;
            }
            unchecked { searchGeneration++; }
            // 输入变化即取消旧结果和后台回调，不能在防抖窗口内启动上一搜索的应用。
            if (searchResults != null) searchResults.Invalidate();
            int ownGeneration = searchGeneration;
            if (searchDebounce == null)
            {
                searchDebounce = new DispatcherTimer(DispatcherPriority.Input, Dispatcher);
                searchDebounce.Interval = TimeSpan.FromMilliseconds(100);
                searchDebounce.Tick += OnSearchDebounce;
            }
            searchDebounce.Stop();
            searchDebounceGeneration = ownGeneration;
            searchDebounce.Start();
        }


        void OnSearchDebounce(object sender, EventArgs e)
        {
            if (searchDebounce == null) return;
            searchDebounce.Stop();
            if (!panelClosed && IsVisible && searchDebounceGeneration == searchGeneration) RenderApps();
        }


        PinnedFilesStore searchPinnedStore;

        List<SearchResult> SearchPinnedFiles(string query)
        {
            List<SearchResult> hits = new List<SearchResult>();
            if (string.IsNullOrWhiteSpace(query)) return hits;
            try
            {
                if (searchPinnedStore == null)
                {
                    searchPinnedStore = new PinnedFilesStore(baseDir);
                    searchPinnedStore.Load();
                }
                else
                {
                    searchPinnedStore.Load();
                }
                List<PinnedFilesStore.Item> matched = searchPinnedStore.Query(PinnedFilesStore.AllCategory, query);
                HashSet<string> seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (PinnedFilesStore.Item item in matched)
                {
                    if (item == null || string.IsNullOrEmpty(item.Path)) continue;
                    bool exists = File.Exists(item.Path) || Directory.Exists(item.Path);
                    if (!exists) continue;
                    seen.Add(AppPaths.Normalize(item.Path));
                    bool isDir = Directory.Exists(item.Path);
                    hits.Add(new SearchResult
                    {
                        Name = string.IsNullOrEmpty(item.Name) ? Path.GetFileName(item.Path) : item.Name,
                        Path = item.Path,
                        IsFolder = isDir,
                        Ext = isDir ? "" : Path.GetExtension(item.Path).ToLowerInvariant(),
                        Source = "桌面收纳 · " + (string.IsNullOrEmpty(item.Category) ? "常驻" : item.Category)
                    });
                }

                // 同时检索已收纳到桌面文件夹里的真实文件（支持中文/拼音/首字母）
                string deskDir = CurrentDeskFolder();
                if (!string.IsNullOrEmpty(deskDir) && Directory.Exists(deskDir))
                {
                    int storedHits = 0;
                    foreach (string entry in Directory.EnumerateFileSystemEntries(deskDir))
                    {
                        if (storedHits >= 12) break;
                        string name = Path.GetFileName(entry);
                        if (string.IsNullOrWhiteSpace(name) || !SearchRanking.Matches(name, query)) continue;
                        if (!seen.Add(AppPaths.Normalize(entry))) continue;
                        bool isDir = Directory.Exists(entry);
                        hits.Add(new SearchResult
                        {
                            Name = name,
                            Path = entry,
                            IsFolder = isDir,
                            Ext = isDir ? "" : Path.GetExtension(entry).ToLowerInvariant(),
                            Source = "桌面收纳 · 已收纳"
                        });
                        storedHits++;
                    }
                }

                // 补充高频内置快捷动作（收纳桌面 / 体检 / 启动项管理 / 外观 / 设置 / 扫描）
                hits.AddRange(BuiltInActions.Match(query));
            }
            catch { }
            return hits;
        }

        void ExecuteBuiltInAction(string actionId)
        {
            if (string.IsNullOrEmpty(actionId)) return;
            try
            {
                if (searchBox != null && searchBox.Text.Length > 0) searchBox.Clear();
                if (actionId == "collect-desktop") { SwitchCategory(VirtualDesktopCategory); CollectDesktop(); }
                else if (actionId == "health-check") ShowHealthCheckSheet();
                else if (actionId == "startup-manager") HandoffToWorkspace(delegate { StartupManagerWindow.Open(this, null); });
                else if (actionId == "software-tab") SwitchCategory(SoftwareCategory);
                else if (actionId == "desk-tab") SwitchCategory(VirtualDesktopCategory);
                else if (actionId == "appearance") HandoffToWorkspace(delegate { AppearanceDialog.Show(this, baseDir, settings, this, null); });
                else if (actionId == "settings") HandoffToWorkspace(delegate { SettingsWindow.Open(trigger, settings, this, baseDir, SettingsWindow.Section.General); });
                else if (actionId == "rescan-apps") { Rescan(); ShowToast("已重新扫描应用"); }
            }
            catch (Exception ex) { Ui.LogError(ex, "执行快捷动作"); }
        }

        void UpdateSearchFooter()
        {
            if (current == SoftwareCategory || IsDeskTab(current)) return;
            if (footerCount == null || searchResults == null || searchBox == null
                || searchBox.Text.Trim().Length == 0) return;
            footerCount.ToolTip = null;
            int n = searchResults.ShownCount;
            footerCount.Text = n > 0
                ? "找到 " + n + " 条结果"
                : (searchResults.Completed ? "没有结果" : "搜索中…");
            if (footerHint != null)
                footerHint.Text = n > 0 ? "Enter 打开 · Ctrl+Enter 打开位置 · Ctrl+Shift+Enter 管理员" : "换个关键词或拼音首字母试试 · Esc 清空";
        }


        /// <summary>测试用：设置搜索框文字，走与用户输入相同的 TextChanged 路径。</summary>
        internal void TestSetSearchText(string text)
        {
            try
            {
                if (searchBox != null) searchBox.Text = text ?? "";
            }
            catch (Exception ex) { Ui.LogError(ex, "测试：设置搜索文字"); }
        }


        /// <summary>测试用：当前页面的搜索提示。</summary>
        internal string TestSearchHint()
        {
            try { return searchHint == null ? "" : (searchHint.Text ?? ""); }
            catch { return ""; }
        }


        /// <summary>测试用：当前页面的底部快捷提示。</summary>
        internal string TestFooterHint()
        {
            try { return footerHint == null ? "" : (footerHint.Text ?? ""); }
            catch { return ""; }
        }


        /// <summary>测试用：全局搜索结果面板是否可见。</summary>
        internal bool TestSearchResultVisible()
        {
            try
            {
                return searchResultPanel != null
                    && searchResultPanel.Visibility == Visibility.Visible;
            }
            catch { return false; }
        }


        internal int TestSearchResultCount()
        {
            try { return searchResults == null ? 0 : searchResults.ShownCount; }
            catch { return 0; }
        }


        internal bool TestSearchCompleted()
        {
            try { return searchResults != null && searchResults.Completed; }
            catch { return false; }
        }


        /// <summary>测试用：读搜索框文字。</summary>
        internal string TestSearchText()
        {
            try { return searchBox == null ? "" : (searchBox.Text ?? ""); }
            catch { return ""; }
        }
    }
}
