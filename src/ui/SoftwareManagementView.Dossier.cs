using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Media;
using Confidence = Clover.SoftwareInventory.Confidence;
using Instance = Clover.SoftwareInventory.Instance;
using Location = Clover.SoftwareInventory.Location;

namespace Clover
{
    partial class SoftwareManagementView
    {
        static ControlTemplate detailSectionTemplate, pathTextTemplate;

        static TextBox PathText(string text)
        {
            var path = new TextBox
            {
                Text = text, IsReadOnly = true, IsReadOnlyCaretVisible = true,
                TextWrapping = TextWrapping.Wrap, HorizontalAlignment = HorizontalAlignment.Left,
                FontFamily = new FontFamily("Consolas, Microsoft YaHei UI"), FontSize = 12,
                Foreground = Ui.Fg, CaretBrush = Ui.Fg, Background = Brushes.Transparent,
                Margin = new Thickness(0, Ui.S.Xs, 0, Ui.S.Sm), ToolTip = text,
                Template = pathTextTemplate ?? (pathTextTemplate = CreatePathTextTemplate())
            };
            AutomationProperties.SetHelpText(path, "按 Ctrl+C 复制所选文字，按 Ctrl+A 全选，按 Shift+F10 打开菜单。");
            return path;
        }

        static ControlTemplate CreatePathTextTemplate()
        {
            // Detail scrolling belongs to the surrounding pane. The native text editor only needs a content host.
            var host = new FrameworkElementFactory(typeof(Border), "PART_ContentHost");
            host.SetValue(Border.BackgroundProperty, Brushes.Transparent);
            host.SetValue(Border.BorderThicknessProperty, new Thickness(0, 0, 0, 1));
            host.SetValue(Border.BorderBrushProperty, Brushes.Transparent);
            var template = new ControlTemplate(typeof(TextBox)) { VisualTree = host };
            AddRowState(template.Triggers, UIElement.IsKeyboardFocusedProperty, Border.BorderBrushProperty, Ui.Accent, "PART_ContentHost");
            return template;
        }

        readonly Dictionary<string, string> fileFolders = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        readonly Dictionary<string, Task<SoftwareDetails.Preview>> filePreviews = new Dictionary<string, Task<SoftwareDetails.Preview>>(StringComparer.OrdinalIgnoreCase);

        void AddFilePreview(Panel parent, Instance row, Location path)
        {
            string key = "files|" + path.Purpose + "|" + path.Path;
            StackPanel contents = null;
            contents = Section(parent, key, "查看文件", "", changed: open =>
            {
                if (open) ShowFilePreview(contents, key, row, path);
            });
            if (expanded.Contains(key)) ShowFilePreview(contents, key, row, path);
        }

        void ShowFilePreview(StackPanel contents, string key, Instance row, Location path)
        { owner.Dispatcher.Invoke(new Action(() => ReadFilePreviewAsync(contents, key, row, path))); }

        async void ReadFilePreviewAsync(StackPanel contents, string key, Instance row, Location path)
        {
            int revision = dossierRevision;
            string directory;
            if (!fileFolders.TryGetValue(key, out directory)) directory = path.Path;
            contents.Children.Clear();
            contents.Children.Add(Paragraph("正在读取此目录…"));
            Task<SoftwareDetails.Preview> fileRead;
            if (!filePreviews.TryGetValue(directory, out fileRead))
            {
                fileRead = Task.Run(() => SoftwareDetails.ReadFiles(directory));
                if (filePreviews.Count >= 64) filePreviews.Clear();
                filePreviews[directory] = fileRead;
            }
            SoftwareDetails.Preview result;
            try { result = await fileRead; }
            catch (Exception ex)
            {
                if (revision != dossierRevision || disposed) return;
                Ui.LogError(ex, "读取软件目录");
                result = new SoftwareDetails.Preview { Notice = "此目录未能读取。" };
            }
            if (disposed || revision != dossierRevision || detail != row) return;
            string current;
            if (fileFolders.TryGetValue(key, out current) && !SoftwareInventory.Equal(directory, current)) return;

            contents.Children.Clear();
            if (!SoftwareInventory.Equal(directory, path.Path))
            {
                var currentPath = PathText(directory);
                AutomationProperties.SetName(currentPath, "当前目录");
                AttachPathMenu(currentPath, new Location { Path = directory, Directory = true, Status = Confidence.Confirmed });
                contents.Children.Add(currentPath);
                contents.Children.Add(ActionButton("返回上级", () => BrowseDirectory(contents, key, row, path, Path.GetDirectoryName(directory))));
            }
            if (result.Items.Count == 0 && result.Notice == null) contents.Children.Add(Paragraph("此目录为空。"));
            foreach (var file in result.Items) AddPreviewItem(contents, key, row, path, file);
            if (result.Limited) contents.Children.Add(Paragraph("预览最多 " + SoftwareDetails.PreviewLimit + " 项。可用「打开位置」查看完整目录。"));
            if (result.Notice != null) contents.Children.Add(Paragraph(result.Notice));
            if (result.Limited && !SoftwareInventory.Equal(directory, path.Path))
                contents.Children.Add(ActionButton("打开当前目录", () => OpenLocation(new Location { Path = directory, Directory = true, Status = Confidence.Confirmed })));
        }

        void BrowseDirectory(StackPanel contents, string key, Instance row, Location path, string folder)
        {
            if (detail != row || !SnapshotCurrent) return;
            fileFolders[key] = folder;
            ShowFilePreview(contents, key, row, path);
        }

        void AddPreviewItem(StackPanel contents, string key, Instance row, Location path, SoftwareDetails.FileItem file)
        {
            string name = Path.GetFileName(file.Path);
            var line = new DockPanel { Margin = new Thickness(0, 0, 0, Ui.S.Xs) };
            var copy = ActionButton("复制", () => Copy(file.Path));
            AutomationProperties.SetName(copy, "复制路径：" + name);
            copy.VerticalAlignment = VerticalAlignment.Center;
            DockPanel.SetDock(copy, Dock.Right);
            line.Children.Add(copy);
            if (file.Directory && !file.Link)
            {
                var browse = ActionButton("查看", () => BrowseDirectory(contents, key, row, path, file.Path));
                AutomationProperties.SetName(browse, "查看目录：" + name);
                browse.VerticalAlignment = VerticalAlignment.Center;
                DockPanel.SetDock(browse, Dock.Right);
                line.Children.Add(browse);
            }
            var info = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, Ui.S.Sm, 0) };
            var label = Ui.T(name + (file.Link ? " · 链接" : file.Directory ? " · 文件夹" : ""), 12, Ui.Fg);
            label.TextWrapping = TextWrapping.Wrap;
            info.Children.Add(label);

            string sizeText = !file.Directory && file.Size >= 0 ? FormatBytes(file.Size) : null;
            string timeText = file.Modified > DateTime.MinValue ? file.Modified.ToString("yyyy-MM-dd HH:mm") : null;
            string metaText = string.Join(" · ", new[] { sizeText, timeText }.Where(s => !string.IsNullOrEmpty(s)));
            if (!string.IsNullOrEmpty(metaText))
            {
                var meta = Ui.T(metaText, 11, Ui.Sub);
                meta.Margin = new Thickness(0, 1, 0, 0);
                info.Children.Add(meta);
            }
            info.ToolTip = string.IsNullOrEmpty(metaText) ? file.Path : file.Path + "\n" + metaText;
            line.Children.Add(info);
            contents.Children.Add(line);
        }

        void DeferredSection(Panel parent, string key, string title, string summary, Action<StackPanel> populate)
        {
            StackPanel contents = null;
            bool populated = false;
            Action show = delegate { if (!populated) { populated = true; populate(contents); } };
            contents = Section(parent, key, title, summary, open => { if (open) show(); });
            if (expanded.Contains(key)) show();
        }

        StackPanel Section(Panel parent, string key, string title, string summary, Action<bool> changed)
        {
            var header = new DockPanel { VerticalAlignment = VerticalAlignment.Center };
            var heading = Ui.T(title, 13, Ui.Fg, FontWeights.SemiBold);
            heading.VerticalAlignment = VerticalAlignment.Center;
            heading.Margin = new Thickness(0, 0, Ui.S.Sm, 0);
            DockPanel.SetDock(heading, Dock.Left);
            header.Children.Add(heading);
            var caption = Ui.T(summary ?? "", 12, Ui.Sub);
            caption.VerticalAlignment = VerticalAlignment.Center;
            caption.TextTrimming = TextTrimming.CharacterEllipsis;
            if (caption.Text.Length > 0) caption.ToolTip = caption.Text;
            header.Children.Add(caption);

            var contents = new StackPanel { Margin = new Thickness(Ui.S.Sm, Ui.S.Xs, Ui.S.Sm, Ui.S.Xs) };
            var expander = new Expander { Header = header, Content = contents, IsExpanded = expanded.Contains(key),
                Foreground = Ui.Fg, Template = detailSectionTemplate ?? (detailSectionTemplate = CreateDetailSectionTemplate()), Focusable = false };
            AutomationProperties.SetName(expander, title);
            AutomationProperties.SetHelpText(expander, summary ?? "");
            expander.Expanded += delegate(object sender, RoutedEventArgs e)
            {
                if (e.OriginalSource != expander) return;
                expanded.Add(key);
                if (changed != null) changed(true);
            };
            expander.Collapsed += delegate(object sender, RoutedEventArgs e)
            {
                if (e.OriginalSource != expander) return;
                expanded.Remove(key);
                if (changed != null) changed(false);
            };
            parent.Children.Add(expander);
            return contents;
        }

        static ControlTemplate CreateDetailSectionTemplate()
        {
            var toggleTemplate = new ControlTemplate(typeof(ToggleButton));
            var border = new FrameworkElementFactory(typeof(Border), "DisclosureFrame");
            border.SetValue(Border.MinHeightProperty, 34.0);
            border.SetValue(Border.PaddingProperty, new Thickness(Ui.S.Xs, 3, Ui.S.Xs, 3));
            border.SetValue(Border.CornerRadiusProperty, new CornerRadius(Ui.R.Sm));
            border.SetValue(Border.BorderThicknessProperty, new Thickness(1));
            border.SetValue(Border.BackgroundProperty, Brushes.Transparent);
            var dock = new FrameworkElementFactory(typeof(DockPanel));
            var glyph = new FrameworkElementFactory(typeof(TextBlock), "DisclosureArrow");
            glyph.SetValue(DockPanel.DockProperty, Dock.Left);
            glyph.SetValue(TextBlock.FontFamilyProperty, Ui.Mdl);
            glyph.SetValue(TextBlock.FontSizeProperty, 10.0);
            glyph.SetValue(TextBlock.TextProperty, "\uE76C");
            glyph.SetValue(TextBlock.VerticalAlignmentProperty, VerticalAlignment.Center);
            glyph.SetValue(TextBlock.MarginProperty, new Thickness(0, 0, Ui.S.Sm, 0));
            glyph.SetBinding(TextBlock.ForegroundProperty, new Binding { Source = Ui.Sub });
            dock.AppendChild(glyph);
            var header = new FrameworkElementFactory(typeof(ContentPresenter));
            dock.AppendChild(header);
            border.AppendChild(dock);
            toggleTemplate.VisualTree = border;
            AddRowState(toggleTemplate.Triggers, UIElement.IsMouseOverProperty, Border.BackgroundProperty, Ui.Hover, "DisclosureFrame");
            AddRowState(toggleTemplate.Triggers, UIElement.IsKeyboardFocusedProperty, Border.BorderBrushProperty, Ui.Accent, "DisclosureFrame");
            var checkedTrigger = new Trigger { Property = ToggleButton.IsCheckedProperty, Value = true };
            checkedTrigger.Setters.Add(new Setter(TextBlock.TextProperty, "\uE70D", "DisclosureArrow"));
            toggleTemplate.Triggers.Add(checkedTrigger);

            var expanderTemplate = new ControlTemplate(typeof(Expander));
            var stack = new FrameworkElementFactory(typeof(StackPanel));
            var toggle = new FrameworkElementFactory(typeof(ToggleButton), "HeaderSite");
            toggle.SetValue(Control.TemplateProperty, toggleTemplate);
            toggle.SetBinding(ToggleButton.IsCheckedProperty, new Binding("IsExpanded") { RelativeSource = RelativeSource.TemplatedParent, Mode = BindingMode.TwoWay });
            toggle.SetBinding(ContentControl.ContentProperty, new Binding("Header") { RelativeSource = RelativeSource.TemplatedParent });
            toggle.SetBinding(AutomationProperties.NameProperty, new Binding { Path = new PropertyPath(AutomationProperties.NameProperty), RelativeSource = RelativeSource.TemplatedParent });
            toggle.SetBinding(AutomationProperties.HelpTextProperty, new Binding { Path = new PropertyPath(AutomationProperties.HelpTextProperty), RelativeSource = RelativeSource.TemplatedParent });
            stack.AppendChild(toggle);
            var presenter = new FrameworkElementFactory(typeof(ContentPresenter), "ExpandSite");
            presenter.SetValue(UIElement.VisibilityProperty, Visibility.Collapsed);
            stack.AppendChild(presenter);
            var open = new Trigger { Property = Expander.IsExpandedProperty, Value = true };
            open.Setters.Add(new Setter(UIElement.VisibilityProperty, Visibility.Visible, "ExpandSite"));
            expanderTemplate.Triggers.Add(open);
            expanderTemplate.VisualTree = stack;
            return expanderTemplate;
        }
    }
}
