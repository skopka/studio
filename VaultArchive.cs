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
            AtomicFile.Write(destination, bytes, overwrite: false);
        }
        finally { CryptographicOperations.ZeroMemory(key); }
    }

    public static VaultArchive ReadExport(string source, string password)
    {
        var bytes = File.ReadAllBytes(source);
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
            return new(memberships, [], [entry], []);
        }
        if (selected == null) return new(library.Projects, library.Files, library.Secrets, library.Links);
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
        var entries = library.WithProjects(projects).Secrets.Where(e => included.Contains(e.Title.Id)).ToArray();
        var links = library.Links.Where(l => included.Contains(l.First) && included.Contains(l.Second)
            && (roots.Contains(l.First) || roots.Contains(l.Second))).ToArray();
        return new(projects, files.ToArray(), entries, links);
    }

    public void Validate()
    {
        if (Secrets == null || Links == null || Projects == null || Files == null ||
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
        archive.Validate();
        var local = Session.Library;
        var entries = replace ? new Dictionary<Guid, ProjectSecret>() : local.Secrets.ToDictionary(e => e.Title.Id);
        var initialCount = entries.Count;
        var remap = new Dictionary<Guid, Guid>();
        var ageKeys = entries.Values.Where(e => e.Title.Kind == SecretKind.Age).ToDictionary(e => e.Value, e => e.Title.Id);
        foreach (var entry in archive.Secrets)
        {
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
        foreach (var imported in archive.Projects)
        {
            var index = projects.FindIndex(p => p.Id == imported.Id);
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
                for (int n = 2; projects.Any(p => p.Named(name)); n++) name = $"{imported.Name} ({n})";
                projects.Add(imported with { Name = name, Entries = ids });
            }
        }
        var links = replace ? new List<SecretLink>() : local.Links.ToList();
        foreach (var link in archive.Links)
        {
            var first = remap[link.First];
            var second = remap[link.Second];
            if (first != second && !links.Any(l => l.Includes(first) && l.Includes(second)))
                links.Add(link with { First = first, Second = second });
        }
        var merged = local with
        {
            Files = local.Files.Union(archive.Files).ToArray(),
            Secrets = entries.Values.ToArray(), Links = CheckLinks(links)
        };
        if (!preview) SaveWithProjects(merged.WithProjects(projects.ToArray()));
        var importedCount = entries.Count - initialCount;
        return (importedCount, archive.Secrets.Length - importedCount);
    }
}
