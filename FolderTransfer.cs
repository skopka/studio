namespace Skopka.Studio;

internal sealed partial class SecretManager
{
    // Resolve a destination for preview without creating it in projects.json.
    internal StudioProject ImportDestination(Guid? existingId, string? newName)
    {
        if (existingId is Guid id)
        {
            var project = store.Catalog.Projects.SingleOrDefault(p => p.Id == id)
                ?? throw new InvalidOperationException(Ui.Text("Проект не найден."));
            return new(id, project.Name, Color: project.Color);
        }
        var name = newName?.Trim() ?? "";
        if (name.Length == 0) throw new InvalidOperationException(Ui.Text("Введите название проекта."));
        if (StudioProject.IsReserved(name))
            throw new InvalidOperationException(Ui.Text("Это название используется системным фильтром."));
        if (store.Catalog.Projects.Any(p => name.Equals(p.Name, StringComparison.OrdinalIgnoreCase)))
            throw new InvalidOperationException(Ui.Text("Проект с таким названием уже существует."));
        return new(Guid.NewGuid(), name);
    }

    internal static VaultArchive RouteImport(VaultArchive archive, StudioProject? destination, bool keepFolders)
    {
        if (destination == null) return keepFolders ? archive : archive with { Folders = [] };
        // A targeted import brings in records and links. Source file bindings and
        // project metadata are only restored by the original-projects option.
        var target = new StudioProject(destination.Id, destination.Name, Color: destination.Color)
            { Entries = archive.Secrets.Select(e => e.Title.Id).ToArray() };
        var entries = archive.Secrets.Select(e => e with
        {
            Title = e.Title with { Project = target.Name, PrimaryProject = target.Id }
        }).ToArray();
        var folders = new List<SecretFolder>();
        if (keepFolders && archive.Folders.Length != 0)
        {
            // In a single destination a shared entry has just one location. Prefer
            // its primary project's folder and merge like-named paths segment by segment.
            var byEntry = Library.ByEntry(archive.Projects);
            var primary = archive.Secrets.ToDictionary(e => e.Title.Id, e =>
                byEntry[e.Title.Id].FirstOrDefault(p => p.Id == e.Title.PrimaryProject || p.Named(e.Title.Project))?.Id
                ?? byEntry[e.Title.Id].FirstOrDefault()?.Id);
            var mapped = archive.Folders.Select(f => f with
            {
                ProjectId = target.Id, Entries = f.Entries.Where(id => primary[id] == f.ProjectId).ToArray()
            }).ToArray();
            folders.AddRange(MergeFolders([], mapped, null, [], [], default).Default);
        }
        return new([target], [], entries, archive.Links) { Folders = folders.ToArray() };
    }

    // Match by parent and name, never by splitting a displayed path. A KeePass group
    // can contain a literal slash, and its generated folder ID changes on every import.
    private static (SecretFolder[] Default, SecretFolder[] WithBindings) MergeFolders(
        SecretFolder[] local, SecretFolder[] incoming, Dictionary<Guid, Guid>? remap,
        HashSet<Guid> existing, List<string> changes, CancellationToken token)
    {
        if (incoming.Length == 0) return (local, local);
        var siblings = new Dictionary<(Guid Project, Guid? Parent), Dictionary<string, Guid>>();
        Dictionary<string, Guid> Children(Guid project, Guid? parent)
        {
            if (!siblings.TryGetValue((project, parent), out var children))
                siblings[(project, parent)] = children = new(StringComparer.OrdinalIgnoreCase);
            return children;
        }
        var folders = local.ToDictionary(f => f.Id);
        var placed = new HashSet<(Guid Project, Guid Entry)>();
        foreach (var f in local)
        {
            Children(f.ProjectId, f.ParentId).Add(f.Name, f.Id);
            foreach (var entry in f.Entries) placed.Add((f.ProjectId, entry));
        }
        var added = new Dictionary<Guid, List<Guid>>();
        var optional = new Dictionary<Guid, List<Guid>>();
        var byParent = incoming.ToLookup(f => f.ParentId);
        void Visit(SecretFolder incomingFolder, Guid? parent)
        {
            token.ThrowIfCancellationRequested();
            var project = incomingFolder.ProjectId;
            var children = Children(project, parent);
            if (!children.TryGetValue(incomingFolder.Name, out var id))
            {
                id = folders.ContainsKey(incomingFolder.Id) ? Guid.NewGuid() : incomingFolder.Id;
                folders.Add(id, incomingFolder with { Id = id, ParentId = parent, Entries = [] });
                children.Add(incomingFolder.Name, id);
                if (folders.Count > FolderIndex.MaxFolders) throw VaultArchive.Invalid();
            }
            foreach (var original in incomingFolder.Entries)
            {
                var entry = remap == null ? original : remap[original];
                if (!placed.Add((project, entry))) continue;
                var assignments = existing.Contains(entry) ? optional : added;
                if (!assignments.TryGetValue(id, out var ids)) assignments[id] = ids = [];
                ids.Add(entry);
            }
            foreach (var child in byParent[incomingFolder.Id]) Visit(child, id);
        }
        foreach (var root in byParent[null]) Visit(root, null);
        SecretFolder[] Append(SecretFolder[] source, Dictionary<Guid, List<Guid>> assignments) =>
            source.Select(f => assignments.TryGetValue(f.Id, out var ids)
                ? f with { Entries = [..f.Entries, ..ids] } : f).ToArray();
        var safe = Append(folders.Values.ToArray(), added);
        if (optional.Count == 0) return (safe, safe);
        var index = new FolderIndex(safe);
        foreach (var (id, entries) in optional)
            foreach (var entry in entries) changes.Add($"{Ui.Text("Папка")} {index.Path(id)} ← {entry}");
        return (safe, Append(safe, optional));
    }
}
