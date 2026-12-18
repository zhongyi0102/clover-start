using System;
using System.Linq;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;

namespace Clover
{
    partial class SoftwareManagementView
    {
        void ReadBackground() { owner.Dispatcher.Invoke(new Action(ReadBackgroundAsync)); }

        async void ReadBackgroundAsync()
        {
            if (backgroundReading || startupRevision == StartupStateHub.Revision || snapshot == null
                || detail.Targets.Count == 0 && detail.Entries.All(e => !e.Custom) && string.IsNullOrEmpty(detail.OwnerDirectory)) return;
            var inventory = snapshot;
            var row = detail;
            long revision = StartupStateHub.Revision;
            int generation = dossierRevision;
            var readLinks = owner.SoftwareSystemReaderForTest ?? SoftwareSystemLinks.Read;
            backgroundReading = true;
            try
            {
                await backgroundReader.WaitAsync();
                try
                {
                    if (disposed || !active || generation != dossierRevision || !SnapshotCurrent) return;
                    var result = await StartupManager.RunSta(delegate
                    {
                        StartupManager.Inventory startup;
                        try { startup = startupPlatform.Scan(); }
                        catch (Exception ex)
                        {
                            Ui.LogError(ex, "读取软件自启");
                            startup = new StartupManager.Inventory();
                            startup.Warnings.Add("自启读取受限");
                        }
                        var entries = startup.Entries.Where(e => SoftwareInventory.OwnsStartup(inventory, row, e));
                        return SoftwareSystemLinks.CombineBackground(entries, readLinks(inventory, row, "tasks"),
                            readLinks(inventory, row, "services"), startup.Warnings.Count != 0);
                    });
                    if (!disposed && generation == dossierRevision) { background = result; startupRevision = revision; RenderBackground(); }
                }
                finally { backgroundReader.Release(); }
            }
            catch (Exception ex)
            {
                if (!disposed && generation == dossierRevision)
                { startupRevision = revision; Ui.LogError(ex, "读取软件后台行为"); }
            }
            finally
            {
                if (!disposed && generation == dossierRevision)
                {
                    backgroundReading = false;
                    if (revision != StartupStateHub.Revision) ResumeDossier();
                }
            }
        }

        void RenderBackground()
        {
            if (backgroundHost == null) return;
            backgroundHost.Children.Clear();
            var report = background;
            if (report == null || report.Startup.Length + report.Tasks.Length + report.Services.Length == 0) return;
            string summary = string.Join(" · ", new[] {
                report.Startup.Length == 0 ? null : "自启 " + report.Startup.Length + " 项",
                report.Tasks.Length == 0 ? null : "计划任务 " + report.Tasks.Length + " 项",
                report.Services.Length == 0 ? null : "服务 " + report.Services.Length + " 项"
            }.Where(s => s != null));
            var section = NewDetailRow(backgroundHost);
            DeferredSection(section, "background", "后台行为", summary, panel => FillBackgroundDetails(panel, report));
        }

        void FillBackgroundDetails(Panel panel, SoftwareSystemLinks.Background report)
        {
            if (report.Incomplete) panel.Children.Add(Paragraph("部分后台项目读取受限。"));
            var disabled = report.Startup.Any(e => e.State == StartupManager.State.Disabled);
            if (disabled)
            {
                var filter = new CheckBox { Content = Ui.T("显示已禁用的自启项", 12, Ui.Fg), IsChecked = showDisabled,
                    Margin = new Thickness(0, 0, 0, Ui.S.Sm) };
                AutomationProperties.SetName(filter, "显示已禁用的自启项");
                filter.Checked += delegate { showDisabled = true; RenderBackground(); RestoreBackgroundFilterFocus(); };
                filter.Unchecked += delegate { showDisabled = false; RenderBackground(); RestoreBackgroundFilterFocus(); };
                panel.Children.Add(filter);
            }
            foreach (var entry in report.Startup.Where(e => showDisabled || e.State != StartupManager.State.Disabled))
                panel.Children.Add(Paragraph(entry.Name + " · " + entry.Status + (entry.ManagedPlan == null ? "" : " · 归位创建")
                    + (string.IsNullOrEmpty(entry.Trigger) ? "" : " · " + entry.Trigger)));
            if (report.Startup.Length > 0 && owner != null)
            {
                string filterName = detail != null ? detail.Name : report.Startup[0].Name;
                Button manageStartup = new Button
                {
                    Content = Ui.T("在启动项管理中查看…", 12, Ui.AccentText, FontWeights.SemiBold),
                    Background = Ui.AccentSoft,
                    BorderBrush = Ui.Accent,
                    BorderThickness = new Thickness(1),
                    Padding = new Thickness(10, 4, 10, 4),
                    Margin = new Thickness(0, Ui.S.Xs, 0, Ui.S.Sm),
                    HorizontalAlignment = HorizontalAlignment.Left,
                    Cursor = System.Windows.Input.Cursors.Hand,
                    Template = UiButtons.Template(Ui.R.Sm)
                };
                AutomationProperties.SetName(manageStartup, "在启动项管理中查看此软件的自启项");
                manageStartup.Click += delegate { owner.OpenStartupManagerFor(filterName); };
                panel.Children.Add(manageStartup);
            }
            foreach (var link in report.Tasks)
                panel.Children.Add(Paragraph(link.Name + " · 计划任务 · " + link.Detail.Split('\n')[0]));
            foreach (var link in report.Services)
                panel.Children.Add(Paragraph(link.Name + " · 服务 · " + link.Detail.Split('\n')[0]));
        }

        void RestoreBackgroundFilterFocus()
        {
            if (backgroundHost == null) return;
            backgroundHost.UpdateLayout();
            var border = backgroundHost.Children.OfType<Border>().FirstOrDefault();
            var stack = border == null ? null : border.Child as StackPanel;
            var expander = stack == null ? null : stack.Children.OfType<Expander>().FirstOrDefault();
            var contents = expander == null ? null : expander.Content as StackPanel;
            var filter = contents == null ? null : contents.Children.OfType<CheckBox>().FirstOrDefault();
            if (filter != null) filter.Focus();
        }

    }
}
