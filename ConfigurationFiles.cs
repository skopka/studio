namespace Skopka.Studio;

internal sealed record RecentConfiguration(Guid Space, string Path);
internal sealed record FileAttachment(Guid Id, Guid Project, string Path, string? Syntax, bool? Sops = null, string? DisplayName = null);

internal sealed partial class ProjectStore
{
    internal static readonly StringComparer Paths = OperatingSystem.IsWindows()
        ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
    internal PublicProject? Owner(string file) => Catalog.Projects.FirstOrDefault(p => p.Files.Contains(file, Paths));
    internal FileAttachment? Attachment(string file) => Catalog.Attachments.FirstOrDefault(a => Paths.Equals(a.Path, file));

    // Older catalogs allowed a path in several projects. Keep the first owner in catalog order.
    private static ProjectCatalog Normalize(ProjectCatalog catalog)
    {
        var seen = new HashSet<string>(Paths);
        var projects = catalog.Projects.Select(p => p with { Files = p.Files.Where(seen.Add).ToArray() }).ToArray();
        var previous = catalog.Attachments.DistinctBy(a => a.Path, Paths).ToDictionary(a => a.Path, Paths);
        var attachments = projects.SelectMany(p => p.Files.Select(file =>
        {
            previous.TryGetValue(file, out var saved);
            return saved?.Project == p.Id ? saved : new FileAttachment(Guid.NewGuid(), p.Id, file, saved?.Syntax, DisplayName: saved?.DisplayName);
        })).ToArray();
        var spaces = projects.Select(p => p.Id).Append(Guid.Empty).ToHashSet();
        return catalog with { Projects = projects, Attachments = attachments, Files = catalog.Files.Distinct(Paths).ToArray(),
            Recent = catalog.Recent.Where(r => spaces.Contains(r.Space)).ToArray() };
    }

    internal ProjectCatalog WithRecent(ProjectCatalog catalog, string file)
    {
        var space = catalog.SelectedProject ?? catalog.Projects.FirstOrDefault(p => p.Files.Contains(file, Paths))?.Id ?? Guid.Empty;
        var seen = new HashSet<string>(Paths);
        var recent = catalog.Recent.Prepend(new RecentConfiguration(space, file))
            .Where(r => r.Space != space || seen.Count < 10 && seen.Add(r.Path)).ToArray();
        return catalog with { Recent = recent };
    }

    internal string[] RecentFiles => Catalog.Recent.Where(r => Catalog.SelectedProject == null || r.Space == Catalog.SelectedProject)
        .Select(r => r.Path).Distinct(Paths).Take(10).ToArray();
}

internal sealed partial record Library
{
    // Only the encrypted payload maps local attachment IDs to secret IDs.
    internal Dictionary<Guid, Guid> FileKeys { get; init; } = [];
}

internal sealed partial class Vault
{
    internal Guid AttachedKey(Guid attachment) => Read(root =>
        root.TryGetProperty("FileKeys", out var keys) && keys.ValueKind == System.Text.Json.JsonValueKind.Object &&
        keys.TryGetProperty(attachment.ToString(), out var id) ? id.GetGuid() : Guid.Empty);
}

internal sealed partial class SecretManager
{
    internal PublicProject? FileOwner(string file) => store.Owner(file);
    internal FileAttachment? Attachment(string file) => store.Attachment(file);
    internal string FileLabel(string file) => Attachment(file)?.DisplayName ?? Path.GetFileName(file);
    internal string[] RecentFiles => store.RecentFiles;
    internal void RememberConfiguration(string file) => store.Write(store.WithRecent(store.Catalog, file));
    internal (PublicProject Project, string File)[] ProjectFiles => store.Catalog.Projects
        .Where(p => store.Catalog.SelectedProject == null || p.Id == store.Catalog.SelectedProject)
        .SelectMany(p => p.Files.Select(f => (p, f))).ToArray();

    internal SecretTitle[] ConfigurationKeys(Guid? owner)
    {
        if (!IsOpen) return [];
        if (owner == null) return AgeKeys;
        if (store.Catalog.SelectedProject is Guid scope && scope != owner) return [];
        var members = Projects.FirstOrDefault(p => p.Id == owner)?.Entries.ToHashSet();
        return members == null ? [] : AgeKeys.Where(k => members.Contains(k.Id)).ToArray();
    }

    internal Guid ConfigurationKey(string file)
    {
        if (!IsOpen || Attachment(file) is not { } link) return Guid.Empty;
        var id = Session.AttachedKey(link.Id);
        return id != Guid.Empty && ConfigurationKeys(link.Project).Any(k => k.Id == id) ? id : Guid.Empty;
    }

    internal void SetSopsMode(string file, bool enabled)
    {
        if (Attachment(file) is not { } link || link.Sops == enabled) return;
        var catalog = store.Catalog;
        store.Write(catalog with { Attachments = catalog.Attachments.Select(a =>
            a.Id == link.Id ? a with { Sops = enabled } : a).ToArray() });
    }

    internal void ConfigureFile(string file, Guid project, string? syntax, Guid key, bool? sops = null, string? displayName = null)
    {
        file = Path.GetFullPath(file);
        var before = store.Catalog;
        var previous = Attachment(file);
        if (project != Guid.Empty && !before.Projects.Any(p => p.Id == project))
            throw new InvalidOperationException(Ui.Text("Проект не найден."));
        if (syntax != null && !Configuration.Formats.Contains(syntax))
            throw new InvalidOperationException(Ui.Text("Формат текста"));
        if (key != Guid.Empty && (project == Guid.Empty || !ConfigurationKeys(project).Any(k => k.Id == key)))
            throw new InvalidOperationException(Ui.Text("Ключ должен принадлежать этому проекту."));
        var sameOwner = previous != null && previous.Project == project;
        var link = new FileAttachment(sameOwner ? previous!.Id : Guid.NewGuid(), project, file, syntax,
            sops ?? (key != Guid.Empty ? true : sameOwner ? previous!.Sops : null),
            displayName == null ? previous?.DisplayName : string.IsNullOrWhiteSpace(displayName) ? null : displayName.Trim());
        var projects = before.Projects.Select(p => p with { Files = p.Files.Where(f => !ProjectStore.Paths.Equals(f, file))
            .Concat(p.Id == project ? [file] : Array.Empty<string>()).ToArray() }).ToArray();
        var next = before with
        {
            Projects = projects,
            Files = before.Files.Union([file], ProjectStore.Paths).ToArray(),
            Attachments = before.Attachments.Where(a => !ProjectStore.Paths.Equals(a.Path, file)).Append(link).ToArray()
        };
        var oldKey = previous != null && IsOpen ? Session.AttachedKey(previous.Id) : Guid.Empty;
        // A hidden picker cannot remove an existing key assignment.
        if (sameOwner && IsOpen && key == Guid.Empty && before.SelectedProject != null && before.SelectedProject != project)
            key = oldKey;
        if (!IsOpen || (oldKey == key && (sameOwner || key == Guid.Empty))) { store.Write(next); return; }
        var library = Session.Library;
        if (previous != null) library.FileKeys.Remove(previous.Id);
        if (key != Guid.Empty) library.FileKeys[link.Id] = key;
        Session.Save(library, next);
    }
}
