using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using Confidence = Clover.SoftwareInventory.Confidence;
using Entry = Clover.SoftwareInventory.Entry;
using Instance = Clover.SoftwareInventory.Instance;
using Location = Clover.SoftwareInventory.Location;
using Purpose = Clover.SoftwareInventory.Purpose;
using StorageIssue = Clover.SoftwareStorage.Issue;

namespace Clover
{
    partial class SoftwareManagementView
    {
        readonly HashSet<string> expanded = new HashSet<string>();
        readonly List<LocationDisplay> locationDisplays = new List<LocationDisplay>();
        readonly List<Button> removeEntryButtons = new List<Button>();
        readonly SemaphoreSlim backgroundReader = new SemaphoreSlim(1);
        TextBlock detailStatus, totalSize, totalScope, programNotice;
        Button back, openDirectoryButton, addPortableButton;
        DockPanel detailIdentity;
        StackPanel backgroundHost;
        CancellationTokenSource sizeRead;
        SoftwareStorage.Report sizes;
        SoftwareSystemLinks.Background background;
        bool backgroundReading, showDisabled;
        int dossierRevision;
        long startupRevision = -1;
        string detailMessage = "";

        sealed class LocationDisplay
        {
            internal Location Location;
            internal TextBlock Size, Notice;
        }

        void UpdateCurrentDetail(Instance row)
        {
            if (!SoftwareInventory.Equal(detail.Id, row.Id) || !SoftwareInventory.Equal(detail.Version, row.Version)
                || !SoftwareInventory.Equal(detail.OwnerDirectory, row.OwnerDirectory)) ResetDetail();
            else InvalidateDetail();
            detail = row;
        }

        void ResetDetail()
        {
            InvalidateDetail();
            expanded.Clear();
            showDisabled = false;
            detailMessage = "";
            userLocationEditing = false;
        }

        void InvalidateDetail()
        {
            dossierRevision++;
            CancelDetailRead();
            sizes = null;
            background = null;
            backgroundReading = false;
            startupRevision = -1;
            fileFolders.Clear();
            filePreviews.Clear();
        }

        void CancelDetailRead()
        {
            var running = sizeRead;
            sizeRead = null;
            if (running != null) running.Cancel();
        }

        void RenderDetail(bool preserveScroll)
        {
            double offset = detailScroll.VerticalOffset;
            back = openDirectoryButton = addPortableButton = userLocationButton = null;
            detailStatus = totalSize = totalScope = programNotice = null;
            detailIdentity = null;
            backgroundHost = null;
            locationDisplays.Clear();
            removeEntryButtons.Clear();
            detailHeading.Content = null;
            UpdatePresentation();
            if (detail == null)
            {
                detailBody.Content = wide ? EmptyDetail() : null;
                return;
            }

            var row = detail;
            var header = new StackPanel { Margin = new Thickness(Ui.S.Lg, Ui.S.Lg, Ui.S.Lg, Ui.S.Sm) };
            var heading = new Grid();
            heading.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            heading.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            heading.ColumnDefinitions.Add(new ColumnDefinition());
            heading.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            back = ActionButton("返回清单", Back);
            heading.Children.Add(back);
            detailIdentity = new DockPanel { LastChildFill = true };
            heading.Children.Add(detailIdentity);
            UpdateBackButton();

            var icon = new SoftwareRowIcon { Width = 40, Height = 40, DataContext = detailRow,
                Margin = new Thickness(0, 1, Ui.S.Md, 0), VerticalAlignment = VerticalAlignment.Top };
            DockPanel.SetDock(icon, Dock.Left);
            detailIdentity.Children.Add(icon);
            var identity = new StackPanel();
            var title = Ui.T(detailRow.Name, 23, Ui.Fg, FontWeights.SemiBold);
            title.TextWrapping = TextWrapping.Wrap;
            AutomationProperties.SetHeadingLevel(title, AutomationHeadingLevel.Level1);
            identity.Children.Add(title);
            string meta = string.Join(" · ", new[] { row.Version, row.Publisher }.Where(s => !string.IsNullOrWhiteSpace(s)));
            var metadata = Paragraph(meta);
            metadata.Margin = new Thickness(0, 2, 0, 0);
            if (string.IsNullOrWhiteSpace(meta)) metadata.Visibility = Visibility.Collapsed;
            identity.Children.Add(metadata);
            detailIdentity.Children.Add(identity);

            header.Children.Add(heading);
            var directory = SoftwareStorage.ProgramDirectory(row);
            var actions = new WrapPanel { Margin = new Thickness(0, Ui.S.Sm, 0, 0) };
            if (directory != null && directory.CanInspect && !row.Stale)
            {
                openDirectoryButton = ActionButton("打开目录", () => OpenLocation(directory));
                openDirectoryButton.ToolTip = "在文件资源管理器中打开程序目录";
                actions.Children.Add(openDirectoryButton);
            }
            if (directory != null)
            {
                var copyDirectory = ActionButton("复制路径", () => Copy(directory.Path));
                copyDirectory.ToolTip = "复制上方的程序目录路径";
                actions.Children.Add(copyDirectory);
            }
            if (owner.CanAddPortableEntry(row))
            {
                addPortableButton = ActionButton("添加面板入口", () => AddPortableEntry(row));
                actions.Children.Add(addPortableButton);
            }
            if (!row.Stale && !row.IsComponent && !row.Id.StartsWith("tile:", StringComparison.Ordinal))
            {
                userLocationButton = ActionButton("补充数据位置…", ToggleUserLocationForm);
                actions.Children.Add(userLocationButton);
            }
            AddInstallSummary(header, row, directory, actions);
            userLocationHost = new ContentControl { HorizontalContentAlignment = HorizontalAlignment.Stretch };
            header.Children.Add(userLocationHost);
            RenderUserLocationForm();

            detailStatus = Paragraph("");
            detailStatus.Margin = new Thickness(0, 3, 0, 0);
            AutomationProperties.SetLiveSetting(detailStatus, AutomationLiveSetting.Polite);
            header.Children.Add(detailStatus);
            detailHeading.Content = header;

            var body = new StackPanel { Margin = new Thickness(Ui.S.Lg, 0, Ui.S.Lg, 28) };
            AddLocationSection(body, row, Purpose.Data, "用户数据");
            AddLocationSection(body, row, Purpose.Configuration, "配置");
            AddLocationSection(body, row, Purpose.Cache, "缓存");
            AddLocationSection(body, row, Purpose.Logs, "日志");
            backgroundHost = new StackPanel();
            body.Children.Add(backgroundHost);
            RenderBackground();
            AddLaunchEntries(body, row);
            detailBody.Content = body;
            UpdateDetailActions();
            FillSizes();
            detailScroll.ScrollToVerticalOffset(preserveScroll ? offset : 0);
            ResumeDossier();
        }

        void AddInstallSummary(Panel header, Instance row, Location directory, WrapPanel actions)
        {
            bool hasSize = !row.Stale && CanMeasure(row);
            var left = new StackPanel();
            if (directory != null)
            {
                var location = Ui.T(SoftwareStorage.InstallLocation(row) == null ? "程序所在目录" : "安装路径", 11.5, Ui.Sub);
                left.Children.Add(location);
                var value = PathText(directory.Path);
                value.Margin = new Thickness(0, 3, 0, 0);
                AutomationProperties.SetLabeledBy(value, location);
                AttachPathMenu(value, row.Stale ? null : directory);
                left.Children.Add(value);
            }
            if (hasSize)
            {
                programNotice = Paragraph("");
                programNotice.Margin = new Thickness(0, Ui.S.Xs, 0, 0);
                left.Children.Add(programNotice);
            }
            if (actions != null && actions.Children.Count > 0)
            {
                actions.Margin = new Thickness(0, left.Children.Count > 0 ? Ui.S.Sm : 0, 0, 0);
                left.Children.Add(actions);
            }

            if (left.Children.Count == 0 && !hasSize) return;

            var grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            Grid.SetColumn(left, 0);
            grid.Children.Add(left);

            if (hasSize)
            {
                grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                var metric = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
                var label = Ui.T("已识别占用", 11, Ui.Sub);
                metric.Children.Add(label);
                totalSize = Ui.T("", 18, Ui.Fg, FontWeights.SemiBold);
                totalSize.Margin = new Thickness(0, 2, 0, 0);
                totalSize.ToolTip = "按文件大小统计，磁盘实际占用可能不同。重叠路径只计一次。";
                AutomationProperties.SetLiveSetting(totalSize, AutomationLiveSetting.Polite);
                metric.Children.Add(totalSize);
                totalScope = Paragraph("");
                totalScope.FontSize = 11;
                totalScope.Margin = new Thickness(0, 2, 0, 0);
                metric.Children.Add(totalScope);

                var metricBox = new Border
                {
                    BorderBrush = Ui.Line,
                    BorderThickness = new Thickness(left.Children.Count > 0 ? 1 : 0, 0, 0, 0),
                    Padding = new Thickness(left.Children.Count > 0 ? Ui.S.Md : 0, 2, 4, 2),
                    Margin = new Thickness(left.Children.Count > 0 ? Ui.S.Md : 0, 0, 0, 0),
                    MinWidth = 104,
                    Child = metric
                };
                Grid.SetColumn(metricBox, 1);
                grid.Children.Add(metricBox);
            }

            header.Children.Add(new Border
            {
                Background = Ui.GlassStrip,
                CornerRadius = new CornerRadius(Ui.R.Sm),
                Padding = new Thickness(Ui.S.Md, Ui.S.Sm, Ui.S.Md, Ui.S.Sm),
                Margin = new Thickness(0, Ui.S.Md, 0, 0),
                Child = grid
            });
        }

        static bool CanMeasure(Instance row)
        {
            return row.Locations.Any(p => p.Purpose == Purpose.Program || SoftwareStorage.Visible(p))
                || row.Registration != null || !string.IsNullOrEmpty(row.PackageName);
        }

        static string FormatBytes(long bytes)
        {
            string[] units = { "B", "KB", "MB", "GB", "TB", "PB" };
            double value = bytes;
            int unit = 0;
            while (value >= 1024 && unit < units.Length - 1) { value /= 1024; unit++; }
            return (unit == 0 ? bytes.ToString("N0") : value.ToString(value >= 100 ? "0" : "0.#")) + " " + units[unit];
        }

        static IEnumerable<string> StorageReasons(StorageIssue issues)
        {
            if ((issues & StorageIssue.DriveUnavailable) != 0) yield return "磁盘未连接或尚未就绪";
            if ((issues & StorageIssue.Restricted) != 0) yield return "读取权限受限";
            if ((issues & StorageIssue.Missing) != 0) yield return "位置当前找不到";
            if ((issues & StorageIssue.Changed) != 0) yield return "位置已变化";
            if ((issues & StorageIssue.Link) != 0) yield return "含链接，已跳过";
            if ((issues & StorageIssue.OnlineOnly) != 0) yield return "内容仅在线";
            if ((issues & StorageIssue.Limit) != 0) yield return "达到统计上限";
            if ((issues & StorageIssue.UnsupportedDrive) != 0) yield return "驱动器不在统计范围";
            if ((issues & StorageIssue.Unverified) != 0) yield return "已知位置，内容尚未核实";
            if ((issues & StorageIssue.UnknownProgram) != 0) yield return "安装目录无法确认";
            if ((issues & StorageIssue.ReadError) != 0) yield return "读取失败";
        }

        void FillSizes()
        {
            if (totalSize != null)
            {
                totalSize.Text = sizes == null ? "统计中…" : sizes.Total.Read ? FormatBytes(sizes.Total.Bytes) : "无法统计";
                SetNote(totalScope, sizes == null || !sizes.Total.Read ? "" : string.Join(" · ", new[] {
                    sizes.IncludesData ? null : "仅程序",
                    sizes.Total.Partial ? "部分位置未计入" : null
                }.Where(s => s != null)));
                var programIssues = sizes == null ? StorageIssue.None : sizes.ProgramIssues;
                var notes = StorageReasons(programIssues).ToList();
                if ((programIssues & StorageIssue.Shared) != 0) notes.Add("程序位置与其他安装共用");
                SetNote(programNotice, string.Join("；", notes));
            }
            foreach (var display in locationDisplays)
            {
                if (detail.Stale)
                {
                    display.Size.Text = "";
                    SetNote(display.Notice, "上次发现，当前未核实");
                    continue;
                }
                SoftwareStorage.Size size = null;
                var location = display.Location;
                if (sizes != null) sizes.Paths.TryGetValue(location.Path, out size);
                display.Size.Text = sizes == null ? "统计中…" : size != null && size.Read ? FormatBytes(size.Bytes) : "未计入";
                var reasons = new List<string>();
                if (sizes != null)
                {
                    var issues = size == null ? StorageIssue.ReadError : size.Issues;
                    reasons.AddRange(StorageReasons(issues));
                    if (size != null && size.Read && size.Partial) reasons.Add("仅统计了可读取的部分");
                    if (sizes.SharedPaths.Contains(location.Path)) reasons.Add("与其他安装共用，未计入总占用");
                }
                if (location.Status == Confidence.Pending && location.CanInspect)
                    reasons.Add(location.FromKnownRule ? "按已知位置识别，实际使用待核实" : "用途待核实");
                SetNote(display.Notice, string.Join("；", reasons));
            }
        }

        static void SetNote(TextBlock note, string text)
        {
            note.Text = text;
            note.Visibility = text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        }

        async void ReadSizesAsync()
        {
            if (sizeRead != null || sizes != null || !CanMeasure(detail)) return;
            var row = detail;
            var inventory = snapshot;
            var request = new CancellationTokenSource();
            sizeRead = request;
            try
            {
                var result = await Task.Run(() => SoftwareStorage.Measure(inventory, row, request.Token));
                if (!disposed && sizeRead == request && detail == row) { sizes = result; FillSizes(); }
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                if (!disposed && sizeRead == request)
                {
                    Ui.LogError(ex, "统计软件占用");
                    sizes = new SoftwareStorage.Report { ProgramIssues = StorageIssue.ReadError };
                    FillSizes();
                }
            }
            finally
            {
                if (sizeRead == request) sizeRead = null;
                request.Dispose();
            }
        }

        void AddLocationSection(Panel body, Instance row, Purpose purpose, string name)
        {
            var paths = row.Locations.Where(p => p.Purpose == purpose && SoftwareStorage.Visible(p)).ToArray();
            if (paths.Length == 0) return;
            var section = NewDetailRow(body);
            var title = Ui.T(name, 13, Ui.Fg, FontWeights.SemiBold);
            AutomationProperties.SetHeadingLevel(title, AutomationHeadingLevel.Level2);
            section.Children.Add(title);
            foreach (var item in paths)
            {
                var info = new StackPanel { Margin = new Thickness(0, Ui.S.Sm, 0, 0) };
                var line = new DockPanel();
                var size = Ui.T("", 11.5, Ui.Sub);
                size.Margin = new Thickness(Ui.S.Sm, 0, 0, 0);
                size.VerticalAlignment = VerticalAlignment.Center;
                DockPanel.SetDock(size, Dock.Right);
                line.Children.Add(size);
                var glyph = new TextBlock
                {
                    Text = item.Directory ? "\uE8B7" : "\uE8A5",
                    FontFamily = Ui.Mdl,
                    FontSize = 12,
                    Foreground = Ui.Sub,
                    VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(0, 0, 6, 0)
                };
                DockPanel.SetDock(glyph, Dock.Left);
                line.Children.Add(glyph);
                var usage = Ui.T(string.IsNullOrWhiteSpace(item.Use) ? name : item.Use, 12, Ui.Fg, FontWeights.Medium);
                usage.TextWrapping = TextWrapping.Wrap;
                line.Children.Add(usage);
                info.Children.Add(line);
                var path = PathText(item.Path);
                path.Margin = new Thickness(0, 2, 0, 0);
                path.ToolTip = string.Join("\n", new[] { item.Path, item.Evidence, item.SharedScope }
                    .Where(s => !string.IsNullOrEmpty(s)));
                AutomationProperties.SetLabeledBy(path, usage);
                AttachPathMenu(path, row.Stale ? null : item);
                if (item.FromUser && !row.Stale)
                {
                    var unlink = new MenuItem { Header = "移除位置关联" };
                    unlink.Click += delegate { ChangeUserLocation(row, item.Purpose, item.Path, true); };
                    path.ContextMenu.Items.Add(unlink);
                }
                info.Children.Add(path);
                var notice = Paragraph("");
                notice.Margin = new Thickness(0, 2, 0, 0);
                info.Children.Add(notice);
                locationDisplays.Add(new LocationDisplay { Location = item, Size = size, Notice = notice });
                if (!row.Stale && item.Directory && item.CanInspect && !item.NoFilePreview && (purpose == Purpose.Data || purpose == Purpose.Configuration)
                    && !paths.Any(parent => CanPreviewParent(parent, item))) AddFilePreview(info, row, item);
                section.Children.Add(info);
            }
        }

        static bool CanPreviewParent(Location parent, Location item)
        {
            return parent != item && parent.Directory && parent.CanInspect && !parent.NoFilePreview
                && SoftwareStorage.Contains(parent.Path, item.Path);
        }

        void AttachPathMenu(TextBox value, Location location, string copyLabel = "复制路径")
        {
            var menu = new ContextMenu();
            if (location != null && location.CanInspect)
            {
                var open = new MenuItem { Header = "打开位置" };
                open.Click += delegate { OpenLocation(location); };
                menu.Items.Add(open);

                if (location.Directory && owner != null)
                {
                    var categories = owner.PinnedFileCategories();
                    if (categories != null && categories.Count > 0)
                    {
                        var pinTo = new MenuItem { Header = "固定到长期分类" };
                        foreach (string cat in categories)
                        {
                            string targetCat = cat;
                            var sub = new MenuItem { Header = targetCat };
                            sub.Click += delegate
                            {
                                owner.PinDesktopItemsToCategory(new List<string> { location.Path }, targetCat);
                                SetNotice("已固定目录到「" + targetCat + "」分类（原目录不变）");
                            };
                            pinTo.Items.Add(sub);
                        }
                        menu.Items.Add(pinTo);
                    }
                }
            }
            var copy = new MenuItem { Header = copyLabel };
            copy.Click += delegate { Copy(value.Text); };
            menu.Items.Add(copy);
            menu.Items.Add(new MenuItem { Header = "复制所选文字", Command = ApplicationCommands.Copy, CommandTarget = value });
            value.ContextMenu = menu;
        }

        void AddLaunchEntries(Panel body, Instance row)
        {
            if (row.Stale) return;
            string selectedPath = detailRow.App == null ? null : detailRow.App.Path;
            var entries = row.Entries.Where(e => (e.CanOpen || e.Custom) && owner.IsSoftwareEntryVisible(e)
                    && (IsShortcut(e) || !string.IsNullOrEmpty(e.Target) || !string.IsNullOrEmpty(e.Aumid)))
                .OrderByDescending(e => SoftwareInventory.Equal(e.Path, selectedPath))
                .ThenBy(e => e.Custom)
                .ThenByDescending(IsShortcut).ToArray();
            var merged = row.MergedSources.Concat(detailRow.App == null ? Enumerable.Empty<MergedAppSource>() : detailRow.App.MergedSources)
                .Where(s => owner.IsSoftwareSourceVisible(s.Path)).GroupBy(s => AppPaths.Normalize(s.Path)).Select(g => g.Last()).ToArray();
            if (entries.Length == 0 && merged.Length == 0) return;

            var section = NewDetailRow(body);
            var title = Ui.T("启动入口", 13, Ui.Fg, FontWeights.SemiBold);
            AutomationProperties.SetHeadingLevel(title, AutomationHeadingLevel.Level2);
            section.Children.Add(title);
            if (entries.Length > 0) AddLaunchEntry(section, row, entries[0], !string.Equals(entries[0].Name, detailRow.Name, StringComparison.Ordinal));
            if (entries.Length > 1)
                DeferredSection(section, "launch-entries", "其他入口", (entries.Length - 1) + " 项", contents =>
                {
                    foreach (var entry in entries.Skip(1)) AddLaunchEntry(contents, row, entry, true);
                });
            if (merged.Length > 0)
                DeferredSection(section, "launch-sources", "合并说明", "已合并 " + merged.Length + " 条重复来源", contents =>
                {
                    foreach (var source in merged)
                    {
                        string label = source.Source == AppPaths.SourceRegistry ? "安装登记"
                            : source.Source == AppPaths.SourceAppsFolder ? "Windows 应用列表"
                            : source.Source == AppPaths.SourceStartMenu ? "开始菜单"
                            : source.Source == AppPaths.SourceStartupFolder ? "启动文件夹"
                            : source.Source == AppPaths.SourcePortable ? "便携识别" : source.Source;
                        contents.Children.Add(Paragraph(label + " · " + source.Name + "：" + source.Reason));
                        if (!string.IsNullOrWhiteSpace(source.Path)) AddLaunchPath(contents,
                            source.Source == AppPaths.SourceRegistry ? "登记引用的路径" : "来源路径", source.Path);
                    }
                });
        }

        static bool IsShortcut(Entry entry)
        { return !entry.Custom && (entry.Path ?? "").EndsWith(".lnk", StringComparison.OrdinalIgnoreCase); }

        void AddLaunchEntry(Panel parent, Instance row, Entry entry, bool showName)
        {
            var item = new StackPanel { Margin = new Thickness(0, Ui.S.Sm, 0, 0) };
            string name = showName ? entry.Name : null;
            if (!string.IsNullOrWhiteSpace(entry.Purpose) && (entry.Custom || entry.Purpose != "原有启动入口" && entry.Purpose != "Windows 应用入口"))
                name = string.IsNullOrWhiteSpace(name) ? entry.Purpose : name + " · " + entry.Purpose;
            if (!string.IsNullOrWhiteSpace(name))
            {
                var title = Ui.T(name, 12, Ui.Fg, FontWeights.SemiBold);
                title.TextWrapping = TextWrapping.Wrap;
                title.Margin = new Thickness(0, 0, 0, Ui.S.Xs);
                item.Children.Add(title);
            }
            if (IsShortcut(entry)) AddLaunchPath(item, "快捷方式路径", entry.Path);
            if (!string.IsNullOrEmpty(entry.Target)) AddLaunchPath(item, "启动目标", entry.Target);
            else if (!string.IsNullOrEmpty(entry.Aumid)) item.Children.Add(Paragraph("Windows 应用入口（由系统启动）"));
            if (!string.IsNullOrWhiteSpace(entry.Arguments)) AddLaunchPath(item, "启动参数", entry.Arguments, false);
            if (!string.IsNullOrWhiteSpace(entry.Directory) && (entry.Custom || !SoftwareInventory.Equal(
                ShortcutResolver.NormalizeWorkingDirectory(entry.Directory), ShortcutResolver.NormalizeWorkingDirectory(Path.GetDirectoryName(entry.Target)))))
                AddLaunchPath(item, "起始位置", entry.Directory, directory: true);
            if (entry.RunAs) item.Children.Add(Paragraph("以管理员身份启动"));
            if (entry.WindowStyle != 0 && entry.WindowStyle != 1)
                item.Children.Add(Paragraph(entry.WindowStyle == 7 ? "以最小化方式启动" : entry.WindowStyle == 3 ? "以最大化方式启动" : "使用快捷方式指定的窗口状态"));
            if (entry.Custom && !entry.CanOpen) item.Children.Add(Paragraph("启动目标当前不可用，仍可移除面板入口。"));
            if (owner.CanRemoveSoftwareEntry(entry))
            {
                var remove = ActionButton("移除入口…", () => RemoveCustomLaunchEntry(row, entry));
                AutomationProperties.SetName(remove, "移除入口：" + entry.Name);
                remove.HorizontalAlignment = HorizontalAlignment.Left;
                remove.IsEnabled = !Busy && SnapshotCurrent;
                removeEntryButtons.Add(remove);
                item.Children.Add(remove);
            }
            parent.Children.Add(item);
        }

        void AddLaunchPath(Panel parent, string label, string path, bool canLocate = true, bool directory = false)
        {
            var caption = Ui.T(label, 12, Ui.Sub);
            parent.Children.Add(caption);
            var value = PathText(path);
            AutomationProperties.SetLabeledBy(value, caption);
            var localFile = canLocate && SoftwareInventory.Equal(path, SoftwareInventory.LocalPath(path))
                ? new Location { Path = path, Status = Confidence.Confirmed, Directory = directory } : null;
            AttachPathMenu(value, localFile, canLocate ? "复制路径" : "复制参数");
            parent.Children.Add(value);
        }

        async void RemoveCustomLaunchEntry(Instance row, Entry entry)
        {
            if (disposed || Busy || detail != row || !SnapshotCurrent || !owner.CanRemoveSoftwareEntry(entry)) return;
            SetWriting(true);
            try
            {
                if (!TextPromptDialog.Confirm(owner, "移除面板入口", "仅从归位移除「" + entry.Name
                    + "」。原有启动方式、程序文件、软件数据和系统自启都会保留。", "移除入口", destructive: true)) return;
                if (disposed || !active || detail != row) return;
                string message = await owner.RemoveSoftwareEntry(entry);
                if (disposed) return;
                DetailNotice(message);
                SetNotice(message);
            }
            catch (Exception ex) { if (!disposed) DetailNotice("移除未完成：" + ex.GetBaseException().Message); }
            finally { CompleteWrite(); }
        }

        void ResumeDossier()
        {
            if (disposed || !active || Busy || !SnapshotCurrent || detail == null || detail.Stale) return;
            owner.Dispatcher.Invoke(new Action(ReadSizesAsync));
            ReadBackground();
        }

        FrameworkElement EmptyDetail()
        {
            var empty = new StackPanel { Margin = new Thickness(Ui.S.Lg) };
            empty.Children.Add(Ui.T("软件详情", 18, Ui.Fg, FontWeights.SemiBold));
            var help = Paragraph("选择左侧应用查看详情。"); help.Margin = new Thickness(0, Ui.S.Xs, 0, 0);
            empty.Children.Add(help);
            return empty;
        }

        void UpdateBackButton()
        {
            if (back == null) return;
            string label = wide ? "收起详情" : "返回清单";
            ((TextBlock)back.Content).Text = label;
            back.ToolTip = label + "（Esc）";
            AutomationProperties.SetName(back, label);
            back.VerticalAlignment = VerticalAlignment.Top;
            back.HorizontalAlignment = wide ? HorizontalAlignment.Right : HorizontalAlignment.Left;
            back.Margin = wide ? new Thickness(Ui.S.Sm, 0, 0, 0) : new Thickness(0, 0, 0, Ui.S.Sm);
            Grid.SetColumn(back, wide ? 1 : 0);
            Grid.SetColumnSpan(back, wide ? 1 : 2);
            Grid.SetRow(detailIdentity, wide ? 0 : 1);
            Grid.SetColumnSpan(detailIdentity, wide ? 1 : 2);
        }

        bool IsDetailFocused() { return detailScroll.IsKeyboardFocusWithin; }

        async void OpenLocation(Location path)
        {
            if (path == null || Busy || !SnapshotCurrent) return;
            var row = detail;
            try
            {
                var issue = await Task.Run(() => SoftwareStorage.OpenIssue(path));
                if (disposed || !active || Busy || row != detail || !SnapshotCurrent) return;
                if (issue != StorageIssue.None) { DetailNotice("无法打开位置：" + string.Join("；", StorageReasons(issue))); return; }
                Process.Start("explorer.exe", (path.Directory ? "" : "/select,") + "\"" + path.Path + "\"");
            }
            catch (Exception ex) { if (!disposed && detail == row) DetailNotice("无法打开位置：" + ex.GetBaseException().Message); }
        }

        void Copy(string text)
        {
            string error;
            DetailNotice(ClipboardService.TrySetText(text, out error) ? "已复制" : error);
        }

        void DetailNotice(string message)
        {
            if (disposed || !ShowingDetail) return;
            detailMessage = message;
            UpdateDetailNotice();
        }

        void UpdateDetailNotice()
        {
            if (detailStatus == null || detail == null) return;
            string text = detailMessage;
            if (string.IsNullOrEmpty(text) && SnapshotCurrent)
                text = detail.Stale ? "此安装的资料待重新核对。"
                    : detail.Id.StartsWith("tile:", StringComparison.Ordinal) ? "此应用还没有核对到独立的安装记录。" : "";
            detailStatus.Text = text;
            detailStatus.Visibility = string.IsNullOrEmpty(text) ? Visibility.Collapsed : Visibility.Visible;
        }

        void UpdateDetailActions()
        {
            if (detail == null) return;
            bool ready = !Busy && SnapshotCurrent;
            if (back != null) back.IsEnabled = !Busy;
            if (openDirectoryButton != null) openDirectoryButton.IsEnabled = ready;
            if (addPortableButton != null) addPortableButton.IsEnabled = ready;
            if (userLocationButton != null) userLocationButton.IsEnabled = ready;
            if (userLocationHost != null) userLocationHost.IsEnabled = ready;
            foreach (Button remove in removeEntryButtons) remove.IsEnabled = ready;
            UpdateDetailNotice();
        }

        async void AddPortableEntry(Instance row)
        {
            if (Busy || detail != row || !SnapshotCurrent || !owner.CanAddPortableEntry(row)) return;
            SetWriting(true);
            DetailNotice("正在添加面板入口…");
            try { DetailNotice(await owner.AddPortablePanelEntry(row)); }
            catch (Exception ex) { DetailNotice("添加未完成：" + ex.GetBaseException().Message); }
            finally { CompleteWrite(); }
        }

        static StackPanel NewDetailRow(Panel parent)
        {
            var row = new StackPanel();
            parent.Children.Add(new Border
            {
                Background = System.Windows.Media.Brushes.Transparent,
                BorderBrush = Ui.Line,
                BorderThickness = new Thickness(0, 1, 0, 0),
                Padding = new Thickness(2, Ui.S.Sm, 2, Ui.S.Sm),
                Margin = new Thickness(0, 2, 0, Ui.S.Xs),
                Child = row
            });
            return row;
        }
    }
}
