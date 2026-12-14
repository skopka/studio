using System.Text.Json;

namespace Skopka.Studio;

// Explicit allowlist for unencrypted data. Secret IDs and membership never enter this DTO.
internal sealed record PublicProject(Guid Id, string Name, string Description, string Color, string[] Files)
{
    public static PublicProject From(StudioProject project) =>
        new(project.Id, project.Name, project.Description, project.Color, project.Files);

    public StudioProject ToProject() => new(Id, Name, Description, Color) { Files = Files };
}

internal sealed record ProjectCatalog(PublicProject[] Projects, string[] Files, Guid? SelectedProject)
{
    public RecentConfiguration[] Recent { get; init; } = [];
    public FileAttachment[] Attachments { get; init; } = [];

    public bool IsValid() => !(Recent == null || Attachments == null ||
            Recent.Any(r => r == null || string.IsNullOrWhiteSpace(r.Path)) ||
            Attachments.Any(a => a == null || string.IsNullOrWhiteSpace(a.Path) || a.Id == Guid.Empty ||
                (a.Syntax != null && !Configuration.Formats.Contains(a.Syntax))) ||
            Projects == null || Files == null || Files.Any(string.IsNullOrWhiteSpace) ||
            Projects.Any(p => p == null || p.Id == Guid.Empty || string.IsNullOrWhiteSpace(p.Name) ||
                p.Description == null || p.Files == null || p.Files.Except(Files).Any() ||
                p.Color == null || !System.Text.RegularExpressions.Regex.IsMatch(p.Color, @"\A#[0-9a-fA-F]{6}\z")) ||
            Projects.DistinctBy(p => p.Id).Count() != Projects.Length ||
            Projects.DistinctBy(p => p.Name, StringComparer.OrdinalIgnoreCase).Count() != Projects.Length);
}

internal sealed partial class ProjectStore
{
    private readonly string path;
    public ProjectCatalog Catalog { get; private set; } = new([], [], null);
    public StudioProject[] Projects => Catalog.Projects.Select(p => p.ToProject()).ToArray();

    public ProjectStore(string vaultPath)
    {
        path = Path.Combine(Path.GetDirectoryName(vaultPath)!, "projects.json");
        try
        {
            if (!File.Exists(path)) return;
            var saved = JsonSerializer.Deserialize<ProjectCatalog>(File.ReadAllBytes(path));
            if (saved == null || !saved.IsValid()) throw new JsonException();
            Catalog = Normalize(saved);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            throw new InvalidDataException(Ui.Text("Не удалось прочитать projects.json. Проверьте файл проектов и права доступа."), ex);
        }
    }

    public void Write(ProjectCatalog next)
    {
        next = Normalize(next);
        if (next.SelectedProject != Guid.Empty && !next.Projects.Any(p => p.Id == next.SelectedProject)) next = next with { SelectedProject = null };
        var bytes = JsonSerializer.SerializeToUtf8Bytes(next, new JsonSerializerOptions { WriteIndented = true });
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        AtomicFile.Write(path, bytes);
        Catalog = next;
    }

    public void Save(StudioProject[] projects, string[] files)
    {
        Write(Catalog with { Projects = projects.Select(PublicProject.From).ToArray(), Files = files });
    }

    public void RememberFile(string file)
    {
        var selected = Catalog.SelectedProject;
        var projects = Owner(file) != null ? Catalog.Projects : Catalog.Projects.Select(p => p.Id == selected
            ? p with { Files = [..p.Files, file] } : p).ToArray();
        Write(WithRecent(Catalog with { Projects = projects, Files = Catalog.Files.Union([file], Paths).ToArray() }, file));
    }

    public Library Import(Library legacy)
    {
        var merged = Projects.ToList();
        foreach (var old in legacy.Projects)
        {
            var index = merged.FindIndex(p => p.Id == old.Id);
            if (index >= 0)
            {
                var current = merged[index];
                merged[index] = current with { Entries = old.Entries, Files = current.Files.Union(old.Files).ToArray() };
                continue;
            }
            // A project may have been created before the first unlock of an older vault.
            var name = old.Name;
            for (int suffix = 2; merged.Any(p => p.Named(name)); suffix++) name = $"{old.Name} ({suffix})";
            merged.Add(old with { Name = name });
        }
        var files = Catalog.Files.Union(legacy.Files).Union(merged.SelectMany(p => p.Files)).ToArray();
        Save(merged.ToArray(), files);
        return legacy.WithProjects(merged.ToArray());
    }
}

internal static class AtomicFile
{
    public static void Write(string path, byte[] data, bool overwrite = true)
    {
        var temp = path + "." + Guid.NewGuid().ToString("N");
        try
        {
            var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
            if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            using (var stream = new FileStream(temp, options))
            {
                stream.Write(data);
                stream.Flush(true);
            }
            File.Move(temp, path, overwrite);
        }
        finally { File.Delete(temp); }
    }
}
