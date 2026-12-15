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
    private byte[]? snapshot;

    private void CheckCatalog()
    {
        if (File.Exists(path) != (snapshot != null) ||
            snapshot != null && !snapshot.AsSpan().SequenceEqual(File.ReadAllBytes(path)))
            throw new IOException(Ui.Text("Состояние хранилища изменилось."));
    }
    public ProjectCatalog Catalog { get; private set; } = new([], [], null);
    public StudioProject[] Projects => Catalog.Projects.Select(p => p.ToProject()).ToArray();

    public ProjectStore(string vaultPath)
    {
        path = Path.Combine(Path.GetDirectoryName(vaultPath)!, "projects.json");
        try
        {
            if (File.Exists(path + ".pending"))
            {
                using var lease = StudioLock.Acquire(vaultPath + ".lock");
                RecoverCatalog(vaultPath);
            }
            if (!File.Exists(path)) return;
            snapshot = File.ReadAllBytes(path);
            var saved = JsonSerializer.Deserialize<ProjectCatalog>(snapshot);
            if (saved == null || !saved.IsValid()) throw new JsonException();
            Catalog = Normalize(saved);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            throw new InvalidDataException(Ui.Text("Не удалось прочитать projects.json. Проверьте файл проектов и права доступа."), ex);
        }
    }

    private sealed record Journal(string Before, string After, byte[]? Previous, byte[] Proposed);
    private static string Digest(byte[] data) => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(data));

    private void RecoverCatalog(string vaultPath)
    {
        var pending = path + ".pending";
        var journal = JsonSerializer.Deserialize<Journal>(File.ReadAllBytes(pending)) ?? throw new JsonException();
        string actual = Digest(File.ReadAllBytes(vaultPath));
        if (actual != journal.Before && actual != journal.After) throw new IOException(Ui.Text("Состояние хранилища изменилось."));
        var expected = actual == journal.Before ? journal.Previous : journal.Proposed;
        var current = File.Exists(path) ? File.ReadAllBytes(path) : null;
        bool Same(byte[]? a, byte[]? b) => (a == null) == (b == null) && a.AsSpan().SequenceEqual(b);
        if (!Same(current, expected))
        {
            if (!Same(current, journal.Previous) && !Same(current, journal.Proposed))
                throw new IOException(Ui.Text("Состояние хранилища изменилось."));
            if (expected == null) File.Delete(path);
            else
            {
                if (JsonSerializer.Deserialize<ProjectCatalog>(expected)?.IsValid() != true) throw new JsonException();
                AtomicFile.Write(path, expected);
            }
        }
        File.Delete(pending);
    }

    internal void Commit(string vaultPath, byte[] before, byte[] after, ProjectCatalog next, Action writeVault)
    {
        var pending = path + ".pending";
        CheckCatalog();
        var previous = snapshot;
        next = Prepare(next);
        var proposed = Encode(next);
        if (previous.AsSpan().SequenceEqual(proposed)) { writeVault(); return; }
        var record = new Journal(Digest(before), Digest(after), previous, proposed);
        AtomicFile.Write(pending, JsonSerializer.SerializeToUtf8Bytes(record), false);
        try
        {
            AtomicFile.Write(path, proposed, previous != null, CheckCatalog);
            writeVault();
            snapshot = proposed;
            Catalog = next;
        }
        catch
        {
            RecoverCatalog(vaultPath);
            throw;
        }
        File.Delete(pending);
    }

    private static byte[] Encode(ProjectCatalog next) =>
        JsonSerializer.SerializeToUtf8Bytes(next, new JsonSerializerOptions { WriteIndented = true });

    internal static ProjectCatalog Prepare(ProjectCatalog next)
    {
        next = Normalize(next);
        if (next.SelectedProject != Guid.Empty && !next.Projects.Any(p => p.Id == next.SelectedProject)) next = next with { SelectedProject = null };
        return next;
    }

    public void Write(ProjectCatalog next)
    {
        if (File.Exists(path + ".pending")) throw new IOException(Ui.Text("Состояние хранилища изменилось."));
        next = Prepare(next);
        var bytes = Encode(next);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        if (!File.Exists(path) || !bytes.AsSpan().SequenceEqual(File.ReadAllBytes(path)))
        {
            CheckCatalog();
            AtomicFile.Write(path, bytes, snapshot != null, CheckCatalog);
        }
        snapshot = bytes;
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
    internal static FileStream CreatePrivate(string path)
    {
        if (!OperatingSystem.IsWindows())
            return new FileStream(path, new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write,
                Share = FileShare.None, UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite });
        using var user = System.Security.Principal.WindowsIdentity.GetCurrent();
        var acl = new System.Security.AccessControl.FileSecurity();
        acl.SetAccessRuleProtection(true, false);
        acl.AddAccessRule(new System.Security.AccessControl.FileSystemAccessRule(user.User!,
            System.Security.AccessControl.FileSystemRights.FullControl, System.Security.AccessControl.AccessControlType.Allow));
        return new FileInfo(path).Create(FileMode.CreateNew, System.Security.AccessControl.FileSystemRights.Write,
            FileShare.None, 4096, FileOptions.None, acl);
    }

    public static void Write(string path, byte[] data, bool overwrite = true, Action? check = null)
    {
        var temp = path + "." + Guid.NewGuid().ToString("N");
        try
        {
            using (var stream = CreatePrivate(temp))
            {
                stream.Write(data);
                stream.Flush(true);
            }
            if (overwrite && OperatingSystem.IsWindows() && File.Exists(path))
            {
                if (File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint))
                    throw new IOException(Ui.Text("Нельзя заменять ссылку."));
                const System.Security.AccessControl.AccessControlSections access = System.Security.AccessControl.AccessControlSections.Access;
                var original = new FileInfo(path).GetAccessControl(access).GetSecurityDescriptorSddlForm(access);
                var acl = new System.Security.AccessControl.FileSecurity();
                acl.SetSecurityDescriptorSddlForm(original, access);
                var staged = new FileInfo(temp);
                if (staged.GetAccessControl(access).GetSecurityDescriptorSddlForm(access) != original)
                    staged.SetAccessControl(acl);
                if (staged.GetAccessControl(access).GetSecurityDescriptorSddlForm(access) != original)
                    throw new UnauthorizedAccessException(Ui.Text("Не удалось сохранить права доступа к файлу."));
                check?.Invoke();
                File.Move(temp, path, true);
            }
            else { check?.Invoke(); File.Move(temp, path, overwrite); }
        }
        finally { File.Delete(temp); }
    }
}
