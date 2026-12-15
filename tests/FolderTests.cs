using Skopka.Studio;
using Kp = KeePassXC.Kdbx;

internal static class FolderTests
{
    internal const string Password = "sample-export-password";

    internal static string KeePass(string directory)
    {
        var path = Path.Combine(directory, "groups.kdbx");
        using var db = Kp.KdbxDatabase.Create(Password);
        var work = new Kp.Group { Name = "Work" };
        var nested = new Kp.Group { Name = "Build / Deploy" };
        var trash = new Kp.Group { Name = "Trash" };
        db.RootGroup.AddGroup(work);
        db.RootGroup.AddGroup(trash);
        db.Metadata.RecycleBinUuid = trash.Uuid;
        work.AddGroup(nested);
        work.AddGroup(new Kp.Group { Name = "Build / Deploy" });
        nested.AddGroup(new Kp.Group { Name = "Empty" });
        db.RootGroup.AddEntry(new Kp.Entry { Title = "Root", Password = "sample" });
        work.AddEntry(new Kp.Entry { Title = "Office", Password = "sample" });
        nested.AddEntry(new Kp.Entry { Title = "Deploy", Password = "sample" });
        trash.AddEntry(new Kp.Entry { Title = "Removed", Password = "sample" });
        db.SaveAs(path);
        return path;
    }

    internal static void Check()
    {
        var directory = Directory.CreateTempSubdirectory("studio-folder-tests-");
        try { Check(directory.FullName); }
        finally { directory.Delete(true); }
    }

    private static void Reject(Action action)
    {
        try { action(); }
        catch (Exception ex) when (ex is InvalidOperationException or InvalidDataException) { return; }
        throw new Exception("Invalid folder operation was accepted");
    }

    private static void Check(string dir)
    {
        using var m = new SecretManager(Path.Combine(dir, "vault.bin"));
        m.Create("sample master password");
        var project = m.SaveProject(new StudioProject(Guid.Empty, "Personal"));
        var top = m.SaveFolder(project.Id, null, "Private parent");
        var child = m.SaveFolder(project.Id, top.Id, "Secret folder");
        var entry = m.SaveEntry(new ProjectSecret(new SecretTitle(Guid.Empty, project.Name, "Account"), "sample"), [], folderId: child.Id);
        var sameName = m.AddSecret(project.Name, "Account", "different");
        Reject(() => m.SaveEntry(new ProjectSecret(new SecretTitle(Guid.Empty, project.Name, "Account"), "third"), [], folderId: child.Id));
        m.DeleteEntry(sameName.Id);
        var shared = m.SaveProject(new StudioProject(Guid.Empty, "Shared") { Entries = [entry.Id] });
        var other = m.SaveFolder(shared.Id, null, "Other folder");
        m.MoveToFolder(entry.Id, shared.Id, other.Id);
        Reject(() => m.SaveFolder(project.Id, null, " private PARENT "));
        Reject(() => m.SaveFolder(project.Id, child.Id, "Cycle", top.Id));
        Reject(() => m.MoveToFolder(entry.Id, project.Id, other.Id));
        Reject(() => m.SaveFolder(shared.Id, top.Id, "Foreign"));
        Reject(() => m.SaveFolder(Guid.Empty, null, "No project"));
        Reject(() => m.ImportDestination(null, "shared"));
        Reject(() => m.ImportDestination(null, "Без проекта"));
        m.SaveFolder(project.Id, null, "Renamed", top.Id);
        m.Lock();
        if (m.Folders.Length != 0 || File.ReadAllText(Path.Combine(dir, "projects.json")).Contains("Secret folder"))
            throw new Exception("Folder data exposed outside vault");
        m.Unlock("sample master password");
        var index = new FolderIndex(m.Folders);
        if (index.Path(child.Id) != "Renamed › Secret folder" || index.FolderFor(shared.Id, entry.Id) != other.Id ||
            index.FolderFor(project.Id, entry.Id) != child.Id) throw new Exception("Folder membership after restart");
        m.SaveFolder(project.Id, null, "Unused");
        var one = Path.Combine(dir, "one.skopka");
        m.WriteTransfer(one, TransferFormat.Studio, Password, null, false, false, entry.Id);
        if (m.ReadTransfer(one, Password).Archive.Folders.Length != 3) throw new Exception("Exported unrelated folder");
        var native = Path.Combine(dir, "selected.skopka");
        m.Export(native, Password, [project.Id], false);
        var scoped = m.ReadTransfer(native, Password).Archive;
        if (scoped.Folders.Length != 3 || scoped.Folders.Any(f => f.ProjectId != project.Id))
            throw new Exception("Project export scope");
        Reject(() => (scoped with { Folders = [top with { ParentId = child.Id }, child] }).Validate());
        Reject(() => (scoped with { Folders = [top with { Entries = [Guid.NewGuid()] }] }).Validate());
        Reject(() => (scoped with { Folders = [top, top] }).Validate());
        Reject(() => (scoped with { Folders = [top with { Entries = [entry.Id] }, child with { Entries = [entry.Id] }] }).Validate());
        m.DeleteFolder(child.Id);
        if (new FolderIndex(m.Folders).FolderFor(project.Id, entry.Id) != top.Id) throw new Exception("Parent placement");
        m.DeleteFolder(top.Id);
        if (m.ReadValue(entry.Id) != "sample" || new FolderIndex(m.Folders).FolderFor(shared.Id, entry.Id) != other.Id)
            throw new Exception("Folder deletion destroyed shared data");
        var target = m.ImportDestination(null, "KeePass");
        var file = KeePass(dir);
        var original = m.ReadTransfer(file, Password).Archive;
        if (original.Projects.Single().Name != "Work" || original.Secrets.Length != 3 ||
            original.Secrets.Single(e => e.Title.Name == "Root").Title.Project != "" || original.Folders.Length != 3)
            throw new Exception("Original KeePass projects or recycle bin");
        var imported = m.ReadTransfer(file, Password, destination: target).Archive;
        var deploy = imported.Secrets.Single(s => s.Title.Name == "Deploy").Title.Id;
        if (imported.Folders.Length != 4 || !imported.Folders.Any(f => f.Name == "Build / Deploy (2)") ||
            imported.Projects.Single().Entries.Length != 3 || imported.Folders.Single(f => f.Entries.Contains(deploy)).Name != "Build / Deploy")
            throw new Exception("Lost hierarchy, literal slash or empty group");
        var plan = m.PlanImport(imported, false);
        if (m.Projects.Any(p => p.Id == target.Id) || m.Folders.Any(f => f.ProjectId == target.Id)) throw new Exception("Preview wrote data");
        m.ApplyImport(plan, false);
        var result = m.ReadTransfer(file, Password, destination: m.ImportDestination(target.Id, null)).Archive;
        var again = m.PlanImport(result, false);
        if (again.Imported != 0 || again.Skipped != 3 || again.Changes.Length != 0 || again.Default.Folders.Length != m.Folders.Length)
            throw new Exception("Repeat import created folders or bindings");
        var existing = m.ImportDestination(shared.Id, null);
        var flat = m.ReadTransfer(file, Password, destination: existing, keepFolders: false).Archive;
        if (flat.Folders.Length != 0 || flat.Projects.Single().Entries.Length != 3) throw new Exception("Flat import");
        var otherPlan = m.PlanImport(m.ReadTransfer(file, Password, destination: existing).Archive, false);
        if (otherPlan.Default.Projects.Single(p => p.Id == shared.Id).Entries.Contains(deploy) ||
            otherPlan.Default.Folders.Any(f => f.ProjectId == shared.Id && f.Entries.Contains(deploy)) ||
            !otherPlan.WithBindings.Folders.Any(f => f.ProjectId == shared.Id && f.Entries.Contains(deploy)))
            throw new Exception("Duplicate acquired project or folder without consent");
        var exported = Path.Combine(dir, "roundtrip.kdbx");
        m.WriteTransfer(exported, TransferFormat.KeePass, Password, [target.Id], false, false, null);
        var read = m.ReadTransfer(exported, Password).Archive;
        if (read.Folders.Length != 4 || read.Folders.Single(f => f.Entries.Contains(deploy)).Name != "Build / Deploy")
            throw new Exception("KDBX folder round trip");
        var rerouted = m.ReadTransfer(native, Password, destination: target).Archive;
        if (rerouted.Projects.Single().Id != target.Id || rerouted.Folders.Any(f => f.ProjectId != target.Id))
            throw new Exception("Native destination ignored");
        var env = Path.Combine(dir, "example.env");
        File.WriteAllText(env, "KEY=sample");
        if (m.ReadTransfer(env, null, destination: target).Archive.Projects.Single().Id != target.Id)
            throw new Exception("dotenv destination ignored");
        m.DeleteEntry(deploy);
        if (m.Folders.Any(f => f.Entries.Contains(deploy))) throw new Exception("Stale placement after entry removal");
        m.Import(scoped, true);
        if (m.Folders.Length != 3 || new FolderIndex(m.Folders).FolderFor(project.Id, entry.Id) != child.Id)
            throw new Exception("Native restore failed");
        m.DeleteProject(project.Id, shared.Id);
        if (new FolderIndex(m.Folders).FolderFor(shared.Id, entry.Id) != child.Id || m.Folders.Any(f => f.ProjectId == project.Id))
            throw new Exception("Lost hierarchy when moving project contents");
        Console.WriteLine("PASS: encrypted folders, sharing, archive scope, preview, KeePass tree, destinations, duplicates and flat import");
    }
}
