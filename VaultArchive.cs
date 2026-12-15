using System.Security.Cryptography;
using System.Text.Json;

namespace Skopka.Studio;

internal sealed partial class Vault
{
    private static readonly byte[] ExportHeader = "SKPEX001"u8.ToArray();

    internal void CheckExportPassword(string password)
    {
        if (password.Length < 12) throw new InvalidOperationException(Ui.Text("Нужно минимум 12 символов."));
        if (MatchesPassword(password)) throw new InvalidOperationException(Ui.Text("Выберите пароль, отличный от мастер-пароля."));
    }

    public void Export(string destination, string password, Guid[]? projects, bool includeRelated, bool includeHistory = false, Guid? only = null)
    {
        CheckExportPassword(password);
        if (File.Exists(destination)) throw new IOException(Ui.Text("Файл уже существует. Выберите новое имя."));
        var archive = VaultArchive.Select(Library, projects, includeRelated, includeHistory, only);
        var exportSalt = RandomNumberGenerator.GetBytes(16);
        var key = DeriveKey(password, exportSalt);
        try
        {
            var bytes = EncryptPayload(archive, key, exportSalt, ExportHeader);
            ImportSafety.Check(bytes.Length, ImportSafety.RecoveryLimit);
            archive.Validate();
            AtomicFile.Write(destination, bytes, overwrite: false);
        }
        finally { CryptographicOperations.ZeroMemory(key); }
    }

    public static VaultArchive ReadExport(string source, string password, bool recovery = false)
    {
        using var file = File.OpenRead(source);
        ImportSafety.Check(file.Length, recovery ? ImportSafety.RecoveryLimit : ImportSafety.StudioLimit);
        var bytes = new byte[(int)file.Length];
        file.ReadExactly(bytes);
        if (bytes.Length < 52 || !bytes.AsSpan(0, 8).SequenceEqual(ExportHeader)) throw VaultArchive.Invalid();
        var key = DeriveKey(password, bytes.AsSpan(8, 16));
        try
        {
            var archive = Decrypt(bytes, key, root => root.Deserialize<VaultArchive>() ?? throw VaultArchive.Invalid());
            archive.Validate();
            return archive;
        }
        catch (JsonException) { throw VaultArchive.Invalid(); }
        catch (CryptographicException)
        {
            throw new InvalidDataException(Ui.Text("Неверный пароль экспорта или файл повреждён."));
        }
        finally { CryptographicOperations.ZeroMemory(key); }
    }
}

// Neither the local PIN verifier nor the vault key is part of an export.
internal sealed record VaultArchive(StudioProject[] Projects, string[] Files, ProjectSecret[] Secrets, SecretLink[] Links)
{
    public SecretFolder[] Folders { get; init; } = [];

    internal static InvalidDataException Invalid() => new(Ui.Text("Некорректный файл экспорта Studio."));

    public static VaultArchive Select(Library library, Guid[]? selected, bool includeRelated, bool includeHistory = false, Guid? only = null)
    {
        if (!includeHistory)
            library = library with { Secrets = library.Secrets.Select(e => e with { History = [] }).ToArray() };
        if (only is Guid id)
        {
            var entry = library.Secrets.Single(e => e.Title.Id == id);
            var memberships = library.Projects.Where(p => p.Entries.Contains(id))
                .Select(p => p with { Entries = [id], Files = [], Description = "" }).ToArray();
            var index = new FolderIndex(library.Folders);
            var paths = library.Folders.Where(f => f.Entries.Contains(id))
                .SelectMany(f => index.AncestorsAndSelf(f.Id)).DistinctBy(f => f.Id)
                .Select(f => f with { Entries = f.Entries.Contains(id) ? [id] : [] }).ToArray();
            return new(memberships, [], [entry], []) { Folders = paths };
        }
        if (selected == null) return new(library.Projects, library.Files, library.Secrets, library.Links) { Folders = library.Folders };
        var projects = library.Projects.Where(p => selected.Contains(p.Id)).ToArray();
        var includeUnassigned = selected.Contains(Guid.Empty);
        if (selected.Length == 0 || projects.Length != selected.Where(id => id != Guid.Empty).Distinct().Count())
            throw new InvalidOperationException(Ui.Text("Выберите хотя бы один проект."));
        var roots = projects.SelectMany(p => p.Entries).ToHashSet();
        var files = projects.SelectMany(p => p.Files).ToHashSet();
        if (includeUnassigned)
        {
            var unassigned = StudioProject.Unassigned(library.Secrets.Select(e => e.Title.Id), library.Files, library.Projects);
            roots.UnionWith(unassigned.Entries);
            files.UnionWith(unassigned.Files);
        }
        var included = new HashSet<Guid>(roots);
        if (includeRelated)
        {
            foreach (var link in library.Links)
            {
                if (roots.Contains(link.First)) included.Add(link.Second);
                if (roots.Contains(link.Second)) included.Add(link.First);
            }
        }
        var scoped = library.WithProjects(projects);
        var entries = scoped.Secrets.Where(e => included.Contains(e.Title.Id)).ToArray();
        var links = library.Links.Where(l => included.Contains(l.First) && included.Contains(l.Second)
            && (roots.Contains(l.First) || roots.Contains(l.Second))).ToArray();
        return new(projects, files.ToArray(), entries, links) { Folders = scoped.Folders };
    }

    public void Validate()
    {
        if (Secrets == null || Links == null || Projects == null || Files == null ||
            Secrets.Length > 50000 || Projects.Length > 50000 || Links.Length > 200000 || Files.Length > 200000 ||
            Secrets.Any(e => e?.Title == null || e.Title.Id == Guid.Empty || !Enum.IsDefined(e.Title.Kind) ||
                string.IsNullOrWhiteSpace(e.Title.Name) || e.Title.Project == null || string.IsNullOrEmpty(e.Value) ||
                e.Details == null || e.Passphrase == null || e.PrivateNote == null ||
                e.History == null || e.History.Length > SecretRevision.Limit ||
                e.History.Any(v => v == null || v.Id == Guid.Empty || v.Fields == null || v.Fields.Any(string.IsNullOrWhiteSpace) || string.IsNullOrWhiteSpace(v.Name) ||
                    string.IsNullOrEmpty(v.Value) || v.Details == null || v.Passphrase == null || v.PrivateNote == null) ||
                e.History.DistinctBy(v => v.Id).Count() != e.History.Length) ||
            Projects.Any(p => p == null || p.Entries == null)) throw Invalid();
        var ids = Secrets.Select(e => e.Title.Id).ToHashSet();
        var catalog = new ProjectCatalog(Projects.Select(PublicProject.From).ToArray(), Files, null);
        if (ids.Count != Secrets.Length || !catalog.IsValid() ||
            Projects.Any(p => !ids.IsSupersetOf(p.Entries)) ||
            Links.Any(l => l == null || l.First == l.Second || !ids.Contains(l.First) || !ids.Contains(l.Second)))
            throw Invalid();
        new FolderIndex(Folders).ValidateMemberships(Projects);
    }
}

internal sealed partial class SecretManager
{
    public void Export(string destination, string password, Guid[]? selected, bool includeRelated, bool includeHistory = false) =>
        Session.Export(destination, password, selected, includeRelated, includeHistory);

    public (int Imported, int Skipped) Import(string source, string password, bool replace) =>
        Import(Vault.ReadExport(source, password), replace);

    public (int Imported, int Skipped) Import(VaultArchive archive, bool replace, bool preview = false)
    {
        var plan = PlanImport(archive, replace);
        if (!preview) ApplyImport(plan, false);
        return (plan.Imported, plan.Skipped);
    }

    internal sealed record ImportPlan(object Revision, object Catalog, Library Default, Library? WithBindings,
        int Imported, int Skipped, string[] Changes);

    internal void ApplyImport(ImportPlan plan, bool restoreBindings)
    {
        if (!ReferenceEquals(plan.Revision, Session.Revision) || !ReferenceEquals(plan.Catalog, store.Catalog))
            throw new IOException(Ui.Text("Состояние хранилища изменилось."));
        var chosen = restoreBindings ? plan.WithBindings ?? throw VaultArchive.Invalid() : plan.Default;
        SaveWithProjects(chosen with { Links = CheckLinks(chosen.Links.ToList()) });
    }

    internal int ExportCount(Guid[]? projects, bool related) =>
        VaultArchive.Select(Session.Library, projects, related).Secrets.Length;

    internal ImportPlan PlanImport(VaultArchive archive, bool replace) =>
        BuildPlan(archive, replace, Session.Library, Session.Revision, store.Catalog, default);

    internal Task<ImportPlan> PlanImportAsync(VaultArchive archive, bool replace, CancellationToken token)
    {
        var local = Session.Library;
        var revision = Session.Revision;
        var catalog = store.Catalog;
        return Task.Run(() => BuildPlan(archive, replace, local, revision, catalog, token), token);
    }

    private static ImportPlan BuildPlan(VaultArchive archive, bool replace, Library local, object revision,
        ProjectCatalog catalog, CancellationToken token)
    {
        archive.Validate();
        var entries = replace ? new Dictionary<Guid, ProjectSecret>() : local.Secrets.ToDictionary(e => e.Title.Id);
        var existing = entries.Keys.ToHashSet();
        var initialCount = entries.Count;
        var remap = new Dictionary<Guid, Guid>();
        var ageKeys = entries.Values.Where(e => e.Title.Kind == SecretKind.Age).ToDictionary(e => e.Value, e => e.Title.Id);
        foreach (var entry in archive.Secrets)
        {
            token.ThrowIfCancellationRequested();
            var id = entry.Title.Id;
            if (entry.Title.Kind == SecretKind.Age && !IsAgeKey(entry.Value)) throw VaultArchive.Invalid();
            if (entries.ContainsKey(id)) remap[id] = id;
            else if (entry.Title.Kind == SecretKind.Age && ageKeys.TryGetValue(entry.Value, out var sameKey))
                remap[id] = sameKey;
            else
            {
                entries.Add(id, entry);
                remap[id] = id;
                if (entry.Title.Kind == SecretKind.Age) ageKeys.Add(entry.Value, id);
            }
        }

        // Preserve the local project catalog and settings in both modes.
        var projects = local.Projects.Select(p => replace ? p with { Entries = [] } : p).ToList();
        var positions = projects.Select((p, index) => (p.Id, index)).ToDictionary(x => x.Id, x => x.index);
        var names = projects.Select(p => p.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var imported in archive.Projects)
        {
            token.ThrowIfCancellationRequested();
            var index = positions.GetValueOrDefault(imported.Id, -1);
            var ids = imported.Entries.Select(id => remap[id]).Distinct().ToArray();
            if (index >= 0)
            {
                var current = projects[index];
                projects[index] = current with { Entries = current.Entries.Union(ids).ToArray(),
                    Files = current.Files.Union(imported.Files).ToArray() };
            }
            else
            {
                var name = imported.Name;
                for (int n = 2; !names.Add(name); n++) name = $"{imported.Name} ({n})";
                projects.Add(imported with { Name = name, Entries = ids });
            }
        }
        var links = replace ? new List<SecretLink>() : local.Links.ToList();
        static (Guid, Guid) Pair(Guid a, Guid b) => a.CompareTo(b) < 0 ? (a, b) : (b, a);
        var localLinks = local.Links.ToHashSet();
        var pairs = links.Select(l => Pair(l.First, l.Second)).ToHashSet();
        foreach (var link in archive.Links)
        {
            token.ThrowIfCancellationRequested();
            var first = remap[link.First];
            var second = remap[link.Second];
            if (first != second && pairs.Add(Pair(first, second)))
                links.Add(link with { First = first, Second = second });
        }
        var changes = new List<string>();
        var safeProjects = projects.Select(p =>
        {
            token.ThrowIfCancellationRequested();
            var current = positions.TryGetValue(p.Id, out var i) ? local.Projects[i].Entries.ToHashSet() : [];
            var additions = p.Entries.Where(id => existing.Contains(id) && !current.Contains(id)).ToHashSet();
            foreach (var id in additions) changes.Add($"{p.Name} ← {entries[id].Title.Name} ({id})");
            return p with { Entries = p.Entries.Where(id => !additions.Contains(id)).ToArray() };
        }).ToArray();
        var safeLinks = links.Where(l => replace || localLinks.Contains(l) ||
            !(existing.Contains(l.First) || existing.Contains(l.Second))).ToArray();
        foreach (var link in links.Except(safeLinks))
            changes.Add($"{entries[link.First].Title.Name} ({link.First}) ↔ {entries[link.Second].Title.Name} ({link.Second})");
        var folders = MergeFolders(replace ? [] : local.Folders, archive.Folders, remap, existing, changes, token);
        var merged = local with
        {
            Files = local.Files.Union(archive.Files).ToArray(),
            Secrets = entries.Values.ToArray(), Links = CheckLinks(safeLinks.ToList()), Folders = folders.Default
        };
        var alternate = changes.Count == 0 ? null : (merged with { Links = links.ToArray(), Folders = folders.WithBindings })
            .WithProjects(projects.ToArray());
        var importedCount = entries.Count - initialCount;
        return new(revision, catalog, merged.WithProjects(safeProjects), alternate,
            importedCount, archive.Secrets.Length - importedCount, changes.ToArray());
    }
}
