using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Avalonia.Media;

namespace Skopka.Studio;

internal sealed partial class StudioWindow
{
    private const string FolderGlyph = "M2 4H10L12 6H22V20H2Z M4 8V18H20V8Z";
    private const string AddFolderGlyph = "M2 4H10L12 6H22V20H2Z M4 8V18H20V8Z M11 9H13V12H16V14H13V17H11V14H8V12H11Z";

    // Keep only identifiers for expansion state. Names and placements live on the unlocked page.
    private readonly Dictionary<Guid, bool> secretBranches = [];
    private Guid? revealSecretFolder;

    private void EnableSecretDrag(TreeView tree, Grid panes, Func<SecretTitle, Guid, Guid?, Task> move)
    {
        // Keep the gesture inside Studio. Never put vault data on the system drag clipboard.
        var caption = new TextBlock { MaxWidth = 250, TextTrimming = TextTrimming.CharacterEllipsis };
        var badge = new Border { Child = caption, Padding = new Thickness(10, 5), CornerRadius = new CornerRadius(5),
            BorderThickness = new Thickness(1) };
        var highlight = new Border { CornerRadius = new CornerRadius(4), BorderThickness = new Thickness(2) };
        Paint(highlight, Border.BorderBrushProperty, "AccentInk");
        Paint(badge, Border.BackgroundProperty, "Tint");
        Paint(badge, Border.BorderBrushProperty, "AccentInk");
        Paint(caption, TextBlock.ForegroundProperty, "AccentInk");
        badge.IsVisible = highlight.IsVisible = false;
        var overlay = new Canvas { IsHitTestVisible = false, ClipToBounds = true,
            Children = { highlight, badge } };
        panes.Children.Add(overlay);
        TreeViewItem? source = null, hover = null;
        Guid project = default;
        Guid? from = null;
        Point start = default, point = default;
        IPointer? pointer = null;
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(60) };
        int ticks = 0;
        TreeViewItem? Hit(Point position) => new Rect(tree.Bounds.Size).Contains(position)
            ? (tree.InputHitTest(position) as Visual)?.FindAncestorOfType<TreeViewItem>(includeSelf: true) : null;
        static Guid Project(TreeViewItem? item) => item?.Tag switch
        {
            SecretFolder f => f.ProjectId,
            StudioProject p => p.Id,
            _ => Guid.Empty
        };
        TreeViewItem? Destination()
        {
            var target = Hit(point);
            if (Project(target) != project || (target?.Tag as SecretFolder)?.Id == from) return null;
            return target;
        }
        void Escape(object? sender, KeyEventArgs e)
        {
            if (e.Key == Key.Escape && source != null) { Clear(); e.Handled = true; }
        }
        void Clear()
        {
            RemoveHandler(KeyDownEvent, Escape);
            timer.Stop();
            source = hover = null;
            caption.Text = null;
            badge.IsVisible = highlight.IsVisible = false;
            var captured = pointer;
            pointer = null;
            if (captured?.Captured == tree) captured.Capture(null);
        }
        void Update()
        {
            var target = Destination();
            if (hover != target) ticks = 0;
            hover = target;
            badge.Opacity = target == null ? .55 : 1;
            highlight.IsVisible = false;
            if (target?.Header is not Control header || header.TranslatePoint(default, overlay) is not { } origin) return;
            highlight.Width = Math.Max(0, overlay.Bounds.Width - origin.X - 24);
            highlight.Height = header.Bounds.Height + 6;
            Canvas.SetLeft(highlight, origin.X - 5);
            Canvas.SetTop(highlight, origin.Y - 3);
            highlight.IsVisible = true;
        }
        timer.Tick += (_, _) =>
        {
            if (source == null || !source.IsEffectivelyVisible || !manager.IsOpen || busy) { Clear(); return; }
            if (!new Rect(tree.Bounds.Size).Contains(point)) return;
            var step = point.Y < 22 ? -14 : point.Y > tree.Bounds.Height - 22 ? 14 : 0;
            if (step != 0 && tree.FindDescendantOfType<ScrollViewer>() is { } scroll)
                scroll.Offset = new Vector(scroll.Offset.X, scroll.Offset.Y + step);
            if (hover is { IsExpanded: false, ItemCount: > 0 } && ++ticks == 9) hover.IsExpanded = true;
            Update();
        };
        tree.AddHandler(PointerPressedEvent, (_, e) =>
        {
            if (busy || e.Pointer.Type == PointerType.Touch ||
                e.GetCurrentPoint(tree).Properties.PointerUpdateKind != PointerUpdateKind.LeftButtonPressed) return;
            start = e.GetPosition(tree);
            if (Hit(start) is not { Tag: SecretTitle } row) return;
            var parent = row.FindAncestorOfType<TreeViewItem>();
            project = Project(parent);
            if (project == Guid.Empty) return;
            from = (parent?.Tag as SecretFolder)?.Id;
            source = row;
            pointer = e.Pointer;
            // Wait for release before selecting so a narrow window cannot hide the tree mid-drag.
            pointer.Capture(tree);
            AddHandler(KeyDownEvent, Escape, RoutingStrategies.Tunnel, true);
            e.Handled = true;
        }, RoutingStrategies.Tunnel, true);
        tree.AddHandler(PointerMovedEvent, (_, e) =>
        {
            if (source?.Tag is not SecretTitle entry || pointer != e.Pointer) return;
            if (!e.GetCurrentPoint(tree).Properties.IsLeftButtonPressed) { Clear(); return; }
            point = e.GetPosition(tree);
            if (!badge.IsVisible)
            {
                if (Math.Abs(point.X - start.X) + Math.Abs(point.Y - start.Y) < 7) return;
                badge.IsVisible = true;
                caption.Text = entry.Name;
                badge.Measure(Size.Infinity);
                timer.Start();
            }
            var cursor = e.GetPosition(overlay);
            Canvas.SetLeft(badge, Math.Max(0, Math.Min(cursor.X + 15, overlay.Bounds.Width - badge.DesiredSize.Width)));
            Canvas.SetTop(badge, cursor.Y + 16 + badge.DesiredSize.Height < overlay.Bounds.Height
                ? cursor.Y + 16 : cursor.Y - badge.DesiredSize.Height - 12);
            Update();
            e.Handled = true;
        }, RoutingStrategies.Tunnel, true);
        tree.AddHandler(PointerReleasedEvent, async (_, e) =>
        {
            if (source is not { Tag: SecretTitle entry } row || pointer != e.Pointer ||
                e.InitialPressMouseButton != MouseButton.Left) return;
            point = e.GetPosition(tree);
            bool dragging = badge.IsVisible;
            var target = dragging ? Destination() : Hit(point);
            Clear();
            e.Handled = true;
            if (busy || !manager.IsOpen || pendingSystemLock || !row.IsAttachedToVisualTree()) return;
            if (dragging && target != null) await move(entry, project, (target.Tag as SecretFolder)?.Id);
            else if (!dragging && target == row) { row.Focus(); tree.SelectedItem = row; }
        }, RoutingStrategies.Tunnel, true);
        tree.PointerCaptureLost += (_, e) => { if (e.Source == tree) Clear(); };
        tree.DetachedFromVisualTree += (_, _) => Clear();
    }

    private void PopulateSecretTree(TreeView tree, SecretTitle[] records, FolderIndex index,
        Dictionary<Guid, StudioProject> projects, ILookup<Guid, StudioProject> memberships,
        HashSet<Guid> chosen, HashSet<Guid> favorites, bool filtering, Guid? focus, Guid? focusProject)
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
                bool focused = record.Id == focus && (focusProject == null || focusProject == project.Id);
                if (focused) reveal.Add(project.Id);
                if (folder is not Guid id) continue;
                foreach (var ancestor in index.AncestorsAndSelf(id))
                {
                    counts[ancestor.Id] = counts.GetValueOrDefault(ancestor.Id) + 1;
                    if (focused) reveal.Add(ancestor.Id);
                }
            }
        }
        bool InScope(Guid projectId) => chosen.Count == 0 || chosen.Contains(projectId);
        var children = index.Folders.Where(f => counts.ContainsKey(f.Id) || !filtering && InScope(f.ProjectId))
            .OrderBy(f => f.Name, StringComparer.CurrentCultureIgnoreCase).ToLookup(f => (f.ProjectId, f.ParentId));
        var roots = projects.Values.Where(p => counts.ContainsKey(p.Id) ||
            !filtering && InScope(p.Id) && p.Id != Guid.Empty).ToArray();
        TreeViewItem? selected = null;
        TreeViewItem Entry(SecretTitle entry, Guid projectId)
        {
            var type = Label(KindName(entry.Kind), 13);
            type.Classes.Add("secondary");
            type.VerticalAlignment = VerticalAlignment.Center;
            var title = Label((favorites.Contains(entry.Id) ? "★  " : "") + entry.Name, 14);
            var item = new TreeViewItem { Header = Row(title, type), Tag = entry };
            AutomationProperties.SetName(item, entry.Name);
            if (entry.Id == focus && (focusProject == null || focusProject == projectId)) selected ??= item;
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
                    node.Items.Add(i < subfolders.Length ? Branch(project, subfolders[i]) : Entry(entries![i - subfolders.Length], project.Id));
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
