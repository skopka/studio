namespace Skopka.Studio;

internal sealed class ProjectSelectionException(Exception cause) : IOException(
    Ui.Text("Не удалось сохранить выбор проекта. Проверьте права на запись и убедитесь, что projects.json не занят другой программой."), cause);

internal sealed record StudioProject(Guid Id, string Name, string Description = "", string Color = "#43B79B")
{
    // A null selection means all projects. The empty UUID is reserved for this computed filter.
    public static StudioProject UnassignedOption => new(Guid.Empty, Ui.Text("Без проекта"), Color: "#94A3B8");

    public static StudioProject Unassigned(IEnumerable<Guid> entries, IEnumerable<string> files, StudioProject[] projects) =>
        UnassignedOption with
        {
            Entries = entries.Except(projects.SelectMany(p => p.Entries)).ToArray(),
            Files = files.Except(projects.SelectMany(p => p.Files)).ToArray()
        };

    public static bool IsReserved(string name) =>
        name.Equals("Без проекта", StringComparison.OrdinalIgnoreCase) ||
        name.Equals("No project", StringComparison.OrdinalIgnoreCase);

    public Guid[] Entries { get; init; } = [];
    public string[] Files { get; init; } = [];
    public bool Named(string name) => Name.Equals(name, StringComparison.OrdinalIgnoreCase);
    public override string ToString() => Name;
}

internal sealed partial record Library
{
    public StudioProject[] Projects { get; init; } = [];

    public Library MigrateProjects()
    {
        // Preserve the selection if a legacy vault is quick-locked before its first save.
        static Guid LegacyId(string name) => new Guid(System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes(name)).AsSpan(0, 16));
        var projects = Secrets.GroupBy(e => e.Title.Project, StringComparer.OrdinalIgnoreCase)
            .Where(group => group.Key.Length > 0)
            .Select(group => new StudioProject(LegacyId(group.Key), group.Key)
                { Entries = group.Select(e => e.Title.Id).ToArray() }).ToArray();
        return this with { Projects = projects };
    }

    public Library AssignPrimary(SecretTitle title, string? previous)
    {
        var projects = Projects.ToList();
        if (title.Project.Length > 0 && !projects.Any(p => p.Named(title.Project)))
            projects.Add(new StudioProject(Guid.NewGuid(), title.Project));
        for (int i = 0; i < projects.Count; i++)
        {
            var project = projects[i];
            if (project.Named(title.Project))
            {
                if (!project.Entries.Contains(title.Id))
                    projects[i] = project with { Entries = [..project.Entries, title.Id] };
            }
            else if (previous != null && (title.Project.Length == 0 || project.Named(previous)))
                projects[i] = project with { Entries = project.Entries.Where(id => id != title.Id).ToArray() };
        }
        return this with { Projects = projects.ToArray() };
    }

    public static ILookup<Guid, StudioProject> ByEntry(StudioProject[] projects) =>
        projects.SelectMany(p => p.Entries.Select(id => (id, p))).ToLookup(x => x.id, x => x.p);

    public static SecretTitle ResolveTitle(SecretTitle title, ILookup<Guid, StudioProject> byEntry)
    {
        var memberships = byEntry[title.Id];
        var primary = memberships.FirstOrDefault(p => p.Id == title.PrimaryProject || p.Named(title.Project))
            ?? memberships.FirstOrDefault();
        return title with { Project = primary?.Name ?? "", PrimaryProject = Guid.Empty };
    }

    public Library WithProjects(StudioProject[] projects)
    {
        var byEntry = ByEntry(projects);
        var entries = Secrets.Select(e => e with { Title = ResolveTitle(e.Title, byEntry) }).ToArray();
        return this with { Projects = projects, Secrets = entries, Folders = FolderIndex.Restrict(Folders, projects) };
    }
}

internal sealed partial class SecretManager
{
    private readonly ProjectStore store = new(path);
    private StudioProject[] VisibleProjects => IsOpen ? Session.Projects : store.Projects;
    public StudioProject[] Projects => VisibleProjects.OrderBy(p => p.Name, StringComparer.CurrentCultureIgnoreCase).ToArray();
    public Guid[] EntryIds => IsOpen ? Session.EntryIds : [];
    public StudioProject? CurrentProject
    {
        get
        {
            if (store.Catalog.SelectedProject is not Guid id) return null;
            var projects = VisibleProjects;
            return id == Guid.Empty ? StudioProject.Unassigned(EntryIds, AllFiles, projects)
                : projects.FirstOrDefault(p => p.Id == id);
        }
    }

    public string NewEntryProject => store.Catalog.SelectedProject is Guid id && id != Guid.Empty
        ? store.Catalog.Projects.FirstOrDefault(p => p.Id == id)?.Name ?? "" : "";

    public void SelectProject(Guid? id)
    {
        if (id.HasValue && id != Guid.Empty && !store.Catalog.Projects.Any(p => p.Id == id))
            throw new InvalidOperationException(Ui.Text("Проект не найден."));
        try { store.Write(store.Catalog with { SelectedProject = id }); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new ProjectSelectionException(ex);
        }
    }

    private void SaveWithProjects(Library library)
    {
        Session.Save(library, store.Catalog with
        {
            Projects = library.Projects.Select(PublicProject.From).ToArray(), Files = library.Files
        });
    }

    public StudioProject SaveProject(StudioProject project)
    {
        var projects = VisibleProjects;
        var name = project.Name.Trim();
        if (name.Length == 0) throw new InvalidOperationException(Ui.Text("Введите название проекта."));
        if (StudioProject.IsReserved(name) && !projects.Any(p => p.Id == project.Id && p.Named(name)))
            throw new InvalidOperationException(Ui.Text("Это название используется системным фильтром."));
        if (projects.Any(p => p.Id != project.Id && p.Named(name)))
            throw new InvalidOperationException(Ui.Text("Проект с таким названием уже существует."));
        if (project.Id != Guid.Empty && !projects.Any(p => p.Id == project.Id))
            throw new InvalidOperationException(Ui.Text("Проект не найден."));
        if (project.Files.Any(f => store.Owner(f) is { } owner && owner.Id != project.Id))
            throw new InvalidOperationException(Ui.Text("Файл уже прикреплён к другому проекту."));
        var ids = project.Entries.ToHashSet();
        if (!ids.IsSubsetOf(AllTitles.Select(e => e.Id)) || project.Files.Except(AllFiles).Any())
            throw new InvalidOperationException(Ui.Text("Проверьте состав проекта."));
        project = project with
        {
            Id = project.Id == Guid.Empty ? Guid.NewGuid() : project.Id, Name = name,
            Entries = ids.ToArray(), Files = project.Files.Distinct().ToArray()
        };
        var previous = projects.FirstOrDefault(p => p.Id == project.Id);
        StudioProject[] updated = [..projects.Where(p => p.Id != project.Id), project];
        if (IsOpen && !ids.SetEquals(previous?.Entries ?? []))
            SaveWithProjects(Session.Library.WithProjects(updated));
        else store.Save(updated, AllFiles);
        return project;
    }

    public void DeleteProjectContents(Guid id, string confirmation)
    {
        if (Exists && !IsOpen) throw new InvalidOperationException(Ui.Text("Контейнер заблокирован."));
        var projects = VisibleProjects;
        var source = projects.SingleOrDefault(p => p.Id == id)
            ?? throw new InvalidOperationException(Ui.Text("Проект не найден."));
        if (!string.Equals(source.Name, confirmation, StringComparison.Ordinal))
            throw new InvalidOperationException(Ui.Text("Название проекта не совпадает."));

        var remaining = projects.Where(p => p.Id != id).ToArray();
        var removedPaths = source.Files.Except(remaining.SelectMany(p => p.Files)).ToHashSet();
        var files = AllFiles.Where(path => !removedPaths.Contains(path)).ToArray();
        if (!IsOpen)
        {
            store.Save(remaining, files);
            return;
        }

        var removed = source.Entries.Except(remaining.SelectMany(p => p.Entries)).ToHashSet();
        var library = Session.Library;
        var updated = library with
        {
            Files = files,
            Secrets = library.Secrets.Where(e => !removed.Contains(e.Title.Id)).ToArray(),
            Links = library.Links.Where(link => !removed.Contains(link.First) && !removed.Contains(link.Second)).ToArray()
        };
        SaveWithProjects(updated.WithProjects(remaining));
    }

    public void DeleteProject(Guid id, Guid? moveTo = null)
    {
        var projects = VisibleProjects;
        var source = projects.SingleOrDefault(p => p.Id == id)
            ?? throw new InvalidOperationException(Ui.Text("Проект не найден."));
        var remaining = projects.Where(p => p.Id != id).ToArray();
        if (moveTo is Guid targetId && targetId != Guid.Empty)
        {
            var index = Array.FindIndex(remaining, p => p.Id == targetId);
            if (index < 0) throw new InvalidOperationException(Ui.Text("Проект не найден."));
            if (Exists && !IsOpen) throw new InvalidOperationException(Ui.Text("Контейнер заблокирован."));
            var target = remaining[index];
            remaining[index] = target with
            {
                Entries = target.Entries.Union(source.Entries).ToArray(),
                Files = target.Files.Union(source.Files).ToArray()
            };
        }
        if (IsOpen)
        {
            var original = Session.Library;
            var updated = original.WithProjects(remaining);
            if (moveTo is Guid destination && destination != Guid.Empty)
            {
                var moved = original.Folders.Where(f => f.ProjectId == id)
                    .Select(f => f with { ProjectId = destination }).ToArray();
                updated = updated with { Folders = MergeFolders(updated.Folders, moved, null, [], [], default).Default };
            }
            SaveWithProjects(updated);
        }
        else store.Save(remaining, AllFiles);
    }

    public SecretTitle[] AllTitles => IsOpen ? Session.Titles : [];
    public string[] AllFiles => store.Catalog.Files;
    public IReadOnlyList<string> Files => CurrentProject?.Files ?? AllFiles;
    public SecretTitle[] AgeKeys => FindSecrets(null, "").Where(t => t.Kind == SecretKind.Age).ToArray();
    public int KeyCount => AgeKeys.Length;

    private void RequireAgeKey(Guid id)
    {
        if (!AgeKeys.Any(key => key.Id == id)) throw new InvalidOperationException(Ui.Text("Выберите ключ age"));
    }

    private Library SelectedKeys(Guid id)
    {
        RequireAgeKey(id);
        return Session.KeysFor([id]);
    }

    public SecretTitle[] FindSecrets(string? project, string query, IReadOnlyDictionary<Guid, string[]>? tags = null)
    {
        var filter = CurrentProject?.Entries.ToHashSet();
        var titles = Session.Titles.Where(t => filter == null || filter.Contains(t.Id));
        if (project != null)
        {
            var members = Session.Projects.FirstOrDefault(p => p.Named(project))?.Entries.ToHashSet();
            titles = titles.Where(t => members?.Contains(t.Id) == true);
        }
        var term = query.Trim();
        var matches = term.Length == 0 ? null : Session.Projects
            .Where(p => p.Name.Contains(term, StringComparison.OrdinalIgnoreCase)).SelectMany(p => p.Entries).ToHashSet();
        if (term.Length > 0) tags ??= TagIndex;
        return titles.Where(t => t.Name.Contains(term, StringComparison.OrdinalIgnoreCase) || matches?.Contains(t.Id) == true ||
                (tags != null && tags.TryGetValue(t.Id, out var values) && values.Any(tag => tag.Contains(term, StringComparison.OrdinalIgnoreCase))))
            .OrderBy(t => t.Project, StringComparer.CurrentCultureIgnoreCase)
            .ThenBy(t => t.Name, StringComparer.CurrentCultureIgnoreCase).ToArray();
    }
}
