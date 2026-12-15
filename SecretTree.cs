using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;

namespace Skopka.Studio;

internal sealed partial class StudioWindow
{
    private const string FolderGlyph = "M2 4H10L12 6H22V20H2Z M4 8V18H20V8Z";
    private const string AddFolderGlyph = "M2 4H10L12 6H22V20H2Z M4 8V18H20V8Z M11 9H13V12H16V14H13V17H11V14H8V12H11Z";

    // Keep only identifiers for expansion state. Names and placements live on the unlocked page.
    private readonly Dictionary<Guid, bool> secretBranches = [];
    private Guid? revealSecretFolder;

    private void PopulateSecretTree(TreeView tree, SecretTitle[] records, FolderIndex index,
        Dictionary<Guid, StudioProject> projects, ILookup<Guid, StudioProject> memberships,
        HashSet<Guid> chosen, HashSet<Guid> favorites, bool filtering, Guid? focus)
    {
        var recordsByParent = new Dictionary<(Guid Project, Guid? Parent), List<SecretTitle>>();
        var counts = new Dictionary<Guid, int>();
        var reveal = new HashSet<Guid>();
        if (revealSecretFolder is Guid created && index.Folders.Any(f => f.Id == created))
        {
            reveal.Add(index[created].ProjectId);
            foreach (var ancestor in index.AncestorsAndSelf(created)) reveal.Add(ancestor.Id);
        }
        foreach (var record in records)
        {
            var matches = memberships[record.Id].Where(p => chosen.Count == 0 || chosen.Contains(p.Id)).ToArray();
            // An explicitly included related record still belongs to its own project.
            if (matches.Length == 0)
                matches = [memberships[record.Id].FirstOrDefault(p => p.Named(record.Project)) ?? projects[Guid.Empty]];
            foreach (var project in matches)
            {
                var folder = index.FolderFor(project.Id, record.Id);
                var key = (project.Id, folder);
                if (!recordsByParent.TryGetValue(key, out var list)) recordsByParent[key] = list = [];
                list.Add(record);
                counts[project.Id] = counts.GetValueOrDefault(project.Id) + 1;
                if (record.Id == focus) reveal.Add(project.Id);
                if (folder is not Guid id) continue;
                foreach (var ancestor in index.AncestorsAndSelf(id))
                {
                    counts[ancestor.Id] = counts.GetValueOrDefault(ancestor.Id) + 1;
                    if (record.Id == focus) reveal.Add(ancestor.Id);
                }
            }
        }
        bool InScope(Guid projectId) => chosen.Count == 0 || chosen.Contains(projectId);
        var children = index.Folders.Where(f => counts.ContainsKey(f.Id) || !filtering && InScope(f.ProjectId))
            .OrderBy(f => f.Name, StringComparer.CurrentCultureIgnoreCase).ToLookup(f => (f.ProjectId, f.ParentId));
        var roots = projects.Values.Where(p => counts.ContainsKey(p.Id) ||
            !filtering && InScope(p.Id) && p.Id != Guid.Empty).ToArray();
        TreeViewItem? selected = null;
        TreeViewItem Entry(SecretTitle entry)
        {
            var type = Label(KindName(entry.Kind), 13);
            type.Classes.Add("secondary");
            type.VerticalAlignment = VerticalAlignment.Center;
            var title = Label((favorites.Contains(entry.Id) ? "★  " : "") + entry.Name, 14);
            var item = new TreeViewItem { Header = Row(title, type), Tag = entry };
            AutomationProperties.SetName(item, entry.Name);
            if (entry.Id == focus) selected ??= item;
            return item;
        }
        TreeViewItem Branch(StudioProject project, SecretFolder? folder)
        {
            var id = folder?.Id ?? project.Id;
            var name = folder?.Name ?? project.Name;
            var title = Label(name, 15);
            if (folder == null) title.FontWeight = FontWeight.SemiBold;
            Control icon = folder == null ? ColorDot(project.Color) : Glyph(FolderGlyph);
            var count = Label(counts.GetValueOrDefault(id).ToString(), 13);
            count.Classes.Add("secondary");
            count.VerticalAlignment = VerticalAlignment.Center;
            var node = new TreeViewItem { Header = Row(icon, title, count), Tag = (object?)folder ?? project };
            if (folder != null && id == revealSecretFolder) selected = node;
            AutomationProperties.SetName(node, name);
            if (folder != null)
            {
                var menu = new MenuFlyout();
                void Option(string caption, Func<Task> command)
                {
                    var item = new MenuItem { Header = Ui.Text(caption) };
                    item.Click += async (_, _) => await RunNavigation(command);
                    menu.Items.Add(item);
                }
                Option("Новая вложенная папка", () => ManageFolder(null, id, project.Id));
                Option("Изменить папку", () => ManageFolder(folder, null, project.Id));
                Option("Удалить папку", () => RemoveFolder(folder));
                node.ContextFlyout = menu;
                node.DetachedFromVisualTree += (_, _) => menu.Hide();
            }
            var key = (project.Id, folder?.Id);
            var subfolders = children[key].ToArray();
            var entries = recordsByParent.GetValueOrDefault(key);
            int total = subfolders.Length + (entries?.Count ?? 0);
            if (total == 0) return node;
            // Materialize branches only on expansion, in bounded pages for large groups.
            void Show(int start)
            {
                node.Items.Clear();
                void Jump(int offset, string caption)
                {
                    var more = new Button { Content = Ui.Text(caption) };
                    more.Click += (_, _) => Show(offset);
                    node.Items.Add(more);
                }
                if (start > 0) Jump(start - 150, "Предыдущие элементы");
                var end = Math.Min(total, start + 150);
                for (int i = start; i < end; i++)
                    node.Items.Add(i < subfolders.Length ? Branch(project, subfolders[i]) : Entry(entries![i - subfolders.Length]));
                if (end < total) Jump(end, "Следующие элементы");
            }
            node.Items.Add("…");
            void Populate()
            {
                var target = Array.FindIndex(subfolders, f => reveal.Contains(f.Id));
                if (target < 0 && focus != null && entries?.FindIndex(e => e.Id == focus) is int i && i >= 0)
                    target = subfolders.Length + i;
                Show(Math.Max(0, target) / 150 * 150);
            }
            if (reveal.Contains(id) || filtering && records.Length <= 150 ||
                secretBranches.GetValueOrDefault(id, folder == null && roots.Length <= 8))
            {
                Populate();
                node.IsExpanded = true;
            }
            node.PropertyChanged += (_, e) =>
            {
                if (e.Property != TreeViewItem.IsExpandedProperty) return;
                if (!filtering) secretBranches[id] = node.IsExpanded;
                if (node.IsExpanded && node.Items[0] is string) Populate();
            };
            return node;
        }
        tree.ItemsSource = roots.Select(p => Branch(p, null)).ToArray();
        tree.SelectedItem = selected;
        if (selected != null)
            Avalonia.Threading.Dispatcher.UIThread.Post(() => selected.BringIntoView(), Avalonia.Threading.DispatcherPriority.Loaded);
    }
}
