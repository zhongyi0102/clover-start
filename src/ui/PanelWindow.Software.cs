using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace Clover
{
    partial class PanelWindow
    {
        const string SoftwareSearchHint = "搜索软件名称、拼音、版本或路径…";
        Grid panelBody;
        SoftwareManagementView softwareView;
        internal Func<AppItem[], SoftwareInventory.Snapshot> SoftwareScannerForTest { get; set; }
        internal StartupManager.IPlatform SoftwareStartupPlatformForTest { get; set; }
        internal Func<SoftwareInventory.Snapshot, SoftwareInventory.Instance, string, SoftwareSystemLinks.Group> SoftwareSystemReaderForTest { get; set; }
        internal SoftwareManagementView TestSoftwareView { get { return softwareView; } }

        void EnsureSoftwareSurface()
        {
            if (softwareView != null) return;
            var scan = SoftwareScannerForTest ?? (tiles => SoftwareDiscovery.Scan(baseDir, tiles));
            softwareView = new SoftwareManagementView(this, baseDir, scan, SoftwareStartupPlatformForTest);
            Grid.SetRow(softwareView.Root, 2);
            panelBody.Children.Add(softwareView.Root);
        }

        void RenderSoftwareTab()
        {
            StopDeferredRendering();
            EnsureSoftwareSurface();
            ShowContentLayer(ContentLayer.Software);
            if (searchResults != null) searchResults.Clear();
            if (footerCount != null) { footerCount.Text = ""; footerCount.ToolTip = null; }
            SyncSoftwareSearch();
            softwareView.Enter();
            MarkFirstContentReady();
        }

        internal void SyncSoftwareSearch()
        {
            if (searchBox == null) return;
            if (current != SoftwareCategory || softwareView == null)
            {
                searchBox.IsEnabled = true;
                return;
            }
            searchBox.IsEnabled = !softwareView.Busy;
            if (searchBox.Text != softwareView.Query)
            {
                searchSuppress = true;
                try { searchBox.Text = softwareView.Query; }
                finally { searchSuppress = false; }
            }
            if (searchHint != null)
            {
                searchHint.Text = SoftwareSearchHint;
                searchHint.Visibility = searchBox.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
            }
            if (footerHint != null)
            {
                footerHint.Text = softwareView.ShowingCompactDetail ? "Ctrl+F 搜索 · Esc 返回清单" : !string.IsNullOrWhiteSpace(softwareView.Query)
                    ? "↓ 选择结果 · Enter 查看详情" : softwareView.ShowingDetail
                    ? "Ctrl+F 搜索 · ↑↓ 切换软件 · Esc 收起详情" : "Ctrl+F 搜索 · Enter 查看详情 · F5 刷新";
                footerHint.ToolTip = footerHint.Text;
            }
        }

        internal bool FocusSoftwareSearch(bool selectText)
        {
            if (current != SoftwareCategory || softwareView == null || softwareView.Busy || searchBox == null) return false;
            if (!searchBox.Focus()) return false;
            if (selectText) searchBox.SelectAll();
            return true;
        }

        void OnSoftwareSearchKey(object sender, KeyEventArgs e)
        {
            if (e.Handled || current != SoftwareCategory || softwareView == null || Keyboard.Modifiers != ModifierKeys.None) return;
            if (e.Key == Key.Down) e.Handled = softwareView.FocusSearchResults();
            else if (e.Key == Key.Enter) e.Handled = softwareView.OpenSearchResult();
        }

        void OnSoftwareKey(object sender, KeyEventArgs e)
        {
            if (e.Handled || current != SoftwareCategory || softwareView == null) return;
            if (e.Key == Key.F5) { softwareView.RequestScan(); e.Handled = true; }
            else if (e.Key == Key.F && Keyboard.Modifiers == ModifierKeys.Control) e.Handled = FocusSoftwareSearch(true);
            else if (e.Key == Key.Escape)
            {
                if (softwareView.DismissTypeFilter() || softwareView.Busy) { e.Handled = true; return; }
                if (softwareView.DismissUserLocationForm()) { }
                else if (searchBox.IsKeyboardFocusWithin && searchBox.Text.Length > 0) searchBox.Clear();
                else if (softwareView.ShowingDetail) softwareView.Back();
                else if (searchBox.Text.Length > 0) searchBox.Clear();
                else if (softwareView.OtherInstallations) softwareView.Back();
                else HidePanel();
                e.Handled = true;
            }
        }

        internal Button MakeSoftwareButton(string title, Action action, bool primary)
        {
            Button result = MakeDeskToolButton(title, title, () => Dispatcher.Invoke(action), primary);
            result.Height = 30;
            if (!primary)
            {
                result.Background = Ui.GlassStrip;
                result.BorderBrush = Ui.Line;
                result.MouseLeave += delegate { result.Background = Ui.GlassStrip; };
            }
            result.Template = MakeButtonTemplate(Ui.R.Sm);
            result.Margin = new Thickness(0, 0, Ui.S.Sm, 0);
            return result;
        }

        internal AppItem[] CaptureSoftwareTiles()
        {
            if (catalog == null) return new AppItem[0];
            return catalog.Apps.Where(a => a != null).Select(a => new AppItem
            {
                Path = a.Path, Name = a.Name, Source = a.Source, Launchable = a.Launchable,
                Hidden = a.Hidden, PanelSuppressed = a.PanelSuppressed, AliasPaths = new List<string>(a.AliasPaths),
                MergedSources = new List<MergedAppSource>(a.MergedSources), InstallationTarget = a.InstallationTarget, Aumid = a.Aumid,
                LaunchExecutable = a.LaunchExecutable, LaunchArguments = a.LaunchArguments, LaunchDirectory = a.LaunchDirectory,
                EntryOwner = a.EntryOwner, EntryPurpose = a.EntryPurpose, EntryFingerprint = a.EntryFingerprint, EntryRevision = a.EntryRevision,
            }).ToArray();
        }

        internal List<AppItem> SoftwarePanelApps()
        {
            if (catalog == null) return new List<AppItem>();
            var apps = AllAppsSorted();
            ApplyCustomOrder(apps, "");
            RegroupAllSections(apps);
            return apps;
        }

        internal bool IsUnlinkedPortableVisible(string path)
        {
            if (hiddenApps != null && hiddenApps.IsHidden(path)) return false;
            AppItem tile = FindAppByPath(path);
            return tile == null || IsInAllApps(tile);
        }

        internal bool OtherSoftwareVisible(SoftwareInventory.Instance row)
        {
            if (hiddenApps == null) return true;
            return !row.Targets.Any(hiddenApps.IsHidden) && !row.Aumids.Any(a => hiddenApps.IsHidden(AppPaths.FromAumid(a)))
                && !row.Entries.Any(entry => hiddenApps.IsHidden(entry.Path));
        }

        internal void OpenStartupManagerFor(string appName)
        {
            HandoffToWorkspace(delegate { StartupManagerWindow.Open(this, null, appName); });
        }

        internal void OpenSoftwareForTile(AppItem tile)
        {
            if (panelClosed || !IsVisible || !IsInAllApps(tile) || DeskTransferPending) return;
            EnsureSoftwareSurface();
            if (softwareView.Busy) return;
            if (current != SoftwareCategory)
            {
                SetReturnCategory(current);
                SwitchCategory(SoftwareCategory, true);
            }
            if (current == SoftwareCategory) softwareView.ShowTile(tile.Path);
        }

        Action SoftwareDetailsForSearchResult(SearchResult result)
        {
            if (result == null || result.IsFolder) return null;
            AppItem tile = FindAppByPath(result.Path);
            return IsInAllApps(tile) ? new Action(delegate { OpenSoftwareForTile(FindAppByPath(result.Path)); }) : null;
        }

        internal bool IsSoftwareEntryVisible(SoftwareInventory.Entry entry)
        {
            if (entry.Hidden || (hiddenApps != null && hiddenApps.IsHidden(entry.Path))) return false;
            AppItem currentTile = FindAppByPath(entry.Path);
            return currentTile == null ? !entry.FromTile : !currentTile.Hidden && !currentTile.PanelSuppressed && !currentTile.ExcludedEntry;
        }

        internal bool CanRemoveSoftwareEntry(SoftwareInventory.Entry entry)
        {
            if (!entry.Custom || string.IsNullOrEmpty(entry.Revision) || !(entry.Path ?? "").StartsWith("clover-entry:", StringComparison.Ordinal)) return false;
            AppItem current = FindAppByPath(entry.Path);
            return LaunchEntries.IsCustom(current) && current.Path == entry.Path && current.EntryRevision == entry.Revision && IsSoftwareEntryVisible(entry);
        }

        internal bool IsSoftwareSourceVisible(string path)
        { return hiddenApps == null || !hiddenApps.IsHidden(path); }

        internal async Task<string> RemoveSoftwareEntry(SoftwareInventory.Entry entry)
        {
            if (!CanRemoveSoftwareEntry(entry)) throw new IOException("启动入口已变化，请刷新详情后核对。");
            string id = entry.Path.Substring("clover-entry:".Length), revision = entry.Revision;
            await Task.Run(() => LaunchEntries.Remove(baseDir, id, revision));
            CatalogPreloader.Invalidate();
            RefreshCatalogQuiet();
            return FindAppByPath(entry.Path) == null ? "已移除面板入口。原有启动方式和程序文件保留。"
                : "面板入口已移除，列表未能刷新。可重新打开归位查看。";
        }

        internal bool CanAddPortableEntry(SoftwareInventory.Instance row)
        {
            if (row.Stale || string.IsNullOrEmpty(row.PortablePath) ||
                !row.Locations.Any(p => !p.Directory && SoftwareInventory.Equal(p.Path, row.PortablePath) && p.Status == SoftwareInventory.Confidence.Confirmed)) return false;
            if (hiddenApps != null && hiddenApps.IsHidden(row.PortablePath)) return false;
            var currentTile = FindAppByPath(row.PortablePath);
            return currentTile == null && !row.Entries.Any(e => e.FromTile && SoftwareInventory.Equal(e.Target, row.PortablePath));
        }

        internal async Task<string> AddPortablePanelEntry(SoftwareInventory.Instance row)
        {
            if (!CanAddPortableEntry(row)) return "此程序已有面板入口，或程序位置需要核对。";
            string path = row.PortablePath;
            bool saved = await Task.Run(delegate
            {
                SoftwarePortable.VerifyExecutable(path);
                return Catalog.RegisterManual(baseDir, new AppItem { Path = path, Name = row.Name, Category = Catalog.GuessCategory(row.Name) });
            });
            if (!saved) return "面板入口保存失败。";
            CatalogPreloader.Invalidate();
            SystemSearch.Invalidate();
            RefreshCatalogQuiet();
            return "已添加到「全部」。";
        }

    }
}
