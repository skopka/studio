namespace Skopka.Studio;

// A placement belongs to a project membership. A shared secret can have a different
// location in each project. Absence of a placement means the project root.
internal sealed record SecretFolder(Guid Id, Guid ProjectId, Guid? ParentId, string Name)
{
    public Guid[] Entries { get; init; } = [];
}

internal sealed class FolderIndex
{
    internal const int MaxDepth = 64;
    internal const int MaxFolders = 50000;
    public SecretFolder[] Folders { get; }
    private readonly Dictionary<Guid, SecretFolder> byId = [];
    private readonly Dictionary<(Guid Project, Guid Entry), Guid> placements = [];

    public FolderIndex(SecretFolder[] folders)
    {
        if (folders == null || folders.Length > MaxFolders) throw VaultArchive.Invalid();
        Folders = folders;
        var siblings = new Dictionary<(Guid, Guid?), HashSet<string>>();
        foreach (var f in folders)
        {
            if (f == null || f.Id == Guid.Empty || f.ProjectId == Guid.Empty || f.Entries == null ||
                string.IsNullOrWhiteSpace(f.Name) || f.Name != f.Name.Trim() || !byId.TryAdd(f.Id, f))
                throw VaultArchive.Invalid();
            var parent = (f.ProjectId, f.ParentId);
            if (!siblings.TryGetValue(parent, out var names))
                siblings[parent] = names = new(StringComparer.OrdinalIgnoreCase);
            if (!names.Add(f.Name)) throw VaultArchive.Invalid();
            foreach (var entry in f.Entries)
                if (!placements.TryAdd((f.ProjectId, entry), f.Id)) throw VaultArchive.Invalid();
        }
        // Bounded walks also reject cycles, missing parents and cross-project references.
        foreach (var f in folders)
        {
            int depth = 1;
            var current = f;
            while (current.ParentId is Guid parent)
                if (++depth > MaxDepth || !byId.TryGetValue(parent, out current) || current.ProjectId != f.ProjectId)
                    throw VaultArchive.Invalid();
        }
    }

    public Guid? FolderFor(Guid projectId, Guid entryId) =>
        placements.TryGetValue((projectId, entryId), out var id) ? id : null;

    public SecretFolder this[Guid id] => byId[id];

    public IEnumerable<SecretFolder> AncestorsAndSelf(Guid id)
    {
        for (Guid? next = id; next is Guid key; next = byId[key].ParentId)
            yield return byId[key];
    }

    public string Path(Guid folderId) =>
        string.Join(" › ", AncestorsAndSelf(folderId).Select(f => f.Name).Reverse());

    public void ValidateMemberships(StudioProject[] projects)
    {
        if (Folders.Length == 0) return;
        var members = projects.ToDictionary(p => p.Id, p => p.Entries.ToHashSet());
        foreach (var f in Folders)
            if (!members.TryGetValue(f.ProjectId, out var entries) || !entries.IsSupersetOf(f.Entries))
                throw VaultArchive.Invalid();
    }

    // Projects may have been deleted in the public catalog while the vault was locked.
    // A membership can also be removed without deleting its secret.
    internal static SecretFolder[] Restrict(SecretFolder[] folders, StudioProject[] projects)
    {
        if (folders.Length == 0) return [];
        var members = projects.ToDictionary(p => p.Id, p => p.Entries.ToHashSet());
        return folders.Where(f => members.ContainsKey(f.ProjectId)).Select(f =>
            f with { Entries = f.Entries.Where(members[f.ProjectId].Contains).ToArray() }).ToArray();
    }
}

internal sealed partial record Library
{
    public SecretFolder[] Folders { get; init; } = [];

    internal Library Place(Guid entryId, Guid projectId, Guid? folderId)
    {
        if (folderId == Guid.Empty) folderId = null;
        if (!Projects.Any(p => p.Id == projectId && p.Entries.Contains(entryId)) ||
            folderId != null && !Folders.Any(f => f.Id == folderId && f.ProjectId == projectId))
            throw new InvalidOperationException(Ui.Text("Проверьте проект и папку записи."));
        return this with
        {
            Folders = Folders.Select(f => f.ProjectId != projectId ? f :
                f.Id == folderId ? f with { Entries = f.Entries.Union([entryId]).ToArray() } :
                f.Entries.Contains(entryId) ? f with { Entries = f.Entries.Where(id => id != entryId).ToArray() } : f).ToArray()
        };
    }
}

internal sealed partial class SecretManager
{
    public SecretFolder[] Folders => IsOpen ? Session.Folders : [];

    public SecretFolder SaveFolder(Guid projectId, Guid? parentId, string name, Guid? id = null)
    {
        var library = Session.Library;
        if (!library.Projects.Any(p => p.Id == projectId))
            throw new InvalidOperationException(Ui.Text("Проект не найден."));
        name = name.Trim();
        if (name.Length == 0) throw new InvalidOperationException(Ui.Text("Введите название папки."));
        var folders = library.Folders;
        var old = folders.FirstOrDefault(f => f.Id == id && f.ProjectId == projectId);
        if (id.HasValue && old == null || parentId != null && !folders.Any(f => f.Id == parentId && f.ProjectId == projectId))
            throw new InvalidOperationException(Ui.Text("Папка не найдена."));
        if (folders.Any(f => f.ProjectId == projectId && f.ParentId == parentId && f.Id != id &&
            f.Name.Equals(name, StringComparison.OrdinalIgnoreCase)))
            throw new InvalidOperationException(Ui.Text("В этом месте уже есть папка с таким названием."));
        var saved = new SecretFolder(old?.Id ?? Guid.NewGuid(), projectId, parentId, name) { Entries = old?.Entries ?? [] };
        SecretFolder[] updated = [..folders.Where(f => f.Id != id), saved];
        try { _ = new FolderIndex(updated); }
        catch (InvalidDataException)
        {
            throw new InvalidOperationException(Ui.Text("Проверьте вложенность папок. Допускается до 64 уровней и 50 000 папок."));
        }
        Session.Save(library with { Folders = updated });
        return saved;
    }

    public void MoveToFolder(Guid entryId, Guid projectId, Guid? folderId)
    {
        if (folderId == Guid.Empty) folderId = null;
        var library = Session.Library;
        var moved = library.Place(entryId, projectId, folderId);
        var index = new FolderIndex(library.Folders);
        if (index.FolderFor(projectId, entryId) == folderId) return;
        var title = library.Secrets.Single(e => e.Title.Id == entryId).Title;
        var project = library.Projects.Single(p => p.Id == projectId);
        CheckEntryName(library, index, title, project, folderId);
        Session.Save(moved);
    }

    public void DeleteFolder(Guid id)
    {
        var library = Session.Library;
        var index = new FolderIndex(library.Folders);
        var folder = library.Folders.SingleOrDefault(f => f.Id == id)
            ?? throw new InvalidOperationException(Ui.Text("Папка не найдена."));
        var removed = library.Folders.Where(f => f.ProjectId == folder.ProjectId &&
            index.AncestorsAndSelf(f.Id).Any(a => a.Id == id)).ToDictionary(f => f.Id);
        var remaining = library.Folders.Where(f => !removed.ContainsKey(f.Id)).Select(f => f.Id == folder.ParentId
            ? f with { Entries = [..f.Entries, ..removed.Values.SelectMany(d => d.Entries)] } : f).ToArray();
        Session.Save(library with { Folders = remaining });
    }
}
