using Skopka.Studio;
using Kp = KeePassXC.Kdbx;

internal static class FolderTests
{
    internal const string Password = "sample-export-password";

    internal static string KeePass(string directory, bool includeBookmark = false)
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
        work.AddEntry(new Kp.Entry { Title = "Office", Password = "sample",
            UserName = "local-user", Url = "https://example.org/local", Notes = "local-note" });
        nested.AddEntry(new Kp.Entry { Title = "Deploy", Password = "sample" });
        trash.AddEntry(new Kp.Entry { Title = "Removed", Password = "sample" });
        if (includeBookmark)
        {
            work.AddEntry(new Kp.Entry { Title = "Bookmark", Url = "https://example.org" });
            work.AddEntry(new Kp.Entry { Title = "Empty" });
        }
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

    private static void CheckPasswordless(string dir, VaultArchive preview)
    {
        var sub = Directory.CreateDirectory(Path.Combine(dir, "passwordless")).FullName;
        using var manager = new SecretManager(Path.Combine(sub, "vault.bin"));
        manager.Create("temporary master password");
        manager.Import(preview, false);
        manager.Lock();
        manager.Unlock("temporary master password");
        foreach (var (name, login, url) in new[] { ("Bookmark", "", "https://example.org"),
            ("Username", "alice", ""), ("Both", "bob", "https://example.org/b") })
        {
            var title = manager.AllTitles.Single(t => t.Name == name);
            var details = manager.Details(title.Id);
            if (title.Kind != SecretKind.Login || manager.HasValue(title.Id, SecretField.Value) ||
                details.Login != login || details.Service != url)
                throw new Exception("Lost passwordless KeePass login");
        }
        var link = manager.AllTitles.Single(t => t.Name == "Bookmark");
        var edited = new ProjectSecret(link, "") { Details = manager.Details(link.Id) with { Service = "https://example.org/new" } };
        manager.SaveEntry(edited, []);
        manager.SaveEntry(edited with { Value = "later" }, []);
        var previous = manager.History(link.Id).First();
        if (manager.RevisionMetadata(link.Id, previous.Id).HasValue) throw new Exception("Invented password in history");
        manager.RestoreRevision(link.Id, previous.Id);
        if (manager.ReadValue(link.Id) != "") throw new Exception("Could not restore a passwordless login");
        foreach (var format in new[] { TransferFormat.KeePass, TransferFormat.Studio })
        {
            var path = Path.Combine(sub, "export." + format.Extension());
            manager.WriteTransfer(path, format, Password, null, false, format == TransferFormat.Studio, null);
            var archive = manager.ReadTransfer(path, Password).Archive;
            var saved = archive.Secrets.Single(e => e.Title.Name == "Bookmark");
            if (saved.Title.Kind != SecretKind.Login || saved.Value != "" || saved.Details.Service != edited.Details.Service ||
                archive.KeePassSkipped != 0 || archive.Secrets.Length != preview.Secrets.Length ||
                (format == TransferFormat.Studio && !saved.History.Any(h => h.Value == "")))
                throw new Exception("Incorrect passwordless export: " + format);
        }
        Reject(() => manager.SaveEntry(edited with { Details = new SecretDetails() }, []));
        foreach (var kind in Enum.GetValues<SecretKind>().Where(k => k != SecretKind.Login))
            Reject(() => manager.SaveEntry(new ProjectSecret(new SecretTitle(Guid.Empty, "", "Invalid", kind), "")
                { Details = edited.Details }, []));
        Console.WriteLine("PASS: KeePass username, URL and passwordless logins, editing, history and re-export");
    }

    private static void CheckAgeDuplicates(string dir, SecretManager manager)
    {
        var path = Path.Combine(dir, "duplicates.kdbx");
        var key = "AGE-SECRET-KEY-1" + new string('A', 58);
        using (var db = Kp.KdbxDatabase.Create(Password))
        {
            foreach (var name in new[] { "First", "Second" })
            {
                var item = new Kp.Entry { Title = name, Password = key };
                item.Strings["Studio.kind"] = new Kp.EntryString { Value = "Age" };
                db.RootGroup.AddEntry(item);
            }
            db.SaveAs(path);
        }
        var archive = manager.ReadTransfer(path, Password).Archive;
        var repeated = manager.PlanImport(archive, false).KeePassDuplicates.Single();
        if (repeated is not { Name: "Second", Reason: KeePassSkipReason.RepeatedAgeKey })
            throw new Exception("Missing within-file age duplicate");
        var local = manager.SaveEntry(new ProjectSecret(new SecretTitle(Guid.Empty, "", "Local", SecretKind.Age), key), []);
        var duplicates = manager.PlanImport(archive, false).KeePassDuplicates;
        if (duplicates.Length != 2 || duplicates.Any(d => d.Reason != KeePassSkipReason.ExistingAgeKey) ||
            System.Text.Json.JsonSerializer.Serialize(duplicates).Contains(key))
            throw new Exception("Incorrect or unsafe age duplicate preview");
        manager.DeleteEntry(local.Id);
    }

    internal static string FieldUpdate(string dir, Guid id)
    {
        var path = Path.Combine(dir, "changed.kdbx");
        using var db = Kp.KdbxDatabase.Create(Password);
        var group = new Kp.Group { Name = "Work" };
        db.RootGroup.AddGroup(group);
        group.AddEntry(new Kp.Entry { Uuid = id, Title = "Office", Password = "replacement-password",
            UserName = "incoming-user", Url = "https://example.org/incoming", Notes = "incoming-note" });
        db.SaveAs(path);
        return path;
    }

    private static void CheckFieldUpdates(string dir)
    {
        var sub = Directory.CreateDirectory(Path.Combine(dir, "password-updates")).FullName;
        using var manager = new SecretManager(Path.Combine(sub, "vault.bin"));
        manager.Create("local master password");
        var project = manager.SaveProject(new StudioProject(Guid.Empty, "Personal"));
        var folder = manager.SaveFolder(project.Id, null, "Private");
        var first = manager.SaveEntry(new ProjectSecret(new SecretTitle(Guid.Empty, project.Name, "Local", SecretKind.Login), "old-password")
        {
            Details = new SecretDetails { Login = "local-user", Service = "https://example.org", Tags = "saved", Favorite = true },
            PrivateNote = "local-note"
        }, [], folderId: folder.Id);
        SecretTitle Add(string name, string password) => manager.SaveEntry(
            new ProjectSecret(new SecretTitle(Guid.Empty, project.Name, name, SecretKind.Login), password), []);
        var second = Add("Second", "second-password");
        var same = Add("Same", "same-password");
        var empty = Add("Empty", "keep-password");
        var note = Add("Note", "keep-note-password");
        var token = manager.AddSecret(project.Name, "Token", "keep-token");
        var details = manager.Details(first.Id);
        var source = Path.Combine(sub, "updates.kdbx");
        using (var db = Kp.KdbxDatabase.Create(Password))
        {
            void Entry(SecretTitle title, string password, string notes = "")
            {
                var item = new Kp.Entry { Uuid = title.Id, Title = "Remote " + title.Name,
                    UserName = title == first || title == empty ? "remote-user" : "",
                    Url = title == first ? "https://example.org/new" : "", Password = password, Notes = notes };
                if (notes.Length > 0) item.Strings["Studio.kind"] = new Kp.EntryString { Value = "Login" };
                db.RootGroup.AddEntry(item);
            }
            Entry(first, "new-password", "remote-note");
            Entry(second, "other-password");
            Entry(same, "same-password");
            Entry(empty, "");
            Entry(note, "", "never-a-password");
            Entry(token, "not-a-token");
            db.RootGroup.AddEntry(new Kp.Entry { Title = "Fresh", Password = "fresh-password" });
            db.SaveAs(source);
        }
        var target = manager.ImportDestination(null, "Incoming");
        var archive = manager.ReadTransfer(source, Password, destination: target).Archive;
        var plan = manager.PlanImport(archive, false);
        var changes = plan.KeePassUpdates.Values.Select(update => update.Change).ToArray();
        const KeePassFields all = KeePassFields.Login | KeePassFields.Password | KeePassFields.Url | KeePassFields.Note;
        if (plan.Imported != 1 || plan.Skipped != 6 || plan.KeePassDuplicates.Length != 2 || changes.Length != 4 ||
            plan.KeePassUpdates[first.Id].Change is not { LocalName: "Local", SourceName: "Remote Local", Fields: all } ||
            plan.KeePassUpdates[second.Id].Change.Fields != KeePassFields.Password ||
            plan.KeePassUpdates[empty.Id].Change.Fields != KeePassFields.Login ||
            plan.KeePassUpdates[note.Id].Change.Fields != KeePassFields.Note ||
            manager.PlanImport(archive, true).KeePassUpdates.Count != 0 ||
            manager.PlanImport(archive with { KeePassPaths = null }, false).KeePassUpdates.Count != 0)
            throw new Exception("Incorrect per-field choices");
        string metadata = System.Text.Json.JsonSerializer.Serialize(changes);
        foreach (var value in new[] { "password", "remote-user", "example.org", "remote-note", "local-note" })
            if (metadata.Contains(value)) throw new Exception("Field value exposed in preview metadata");
        Reject(() => manager.ApplyImport(plan, false, new Dictionary<Guid, KeePassFields>
            { [first.Id] = all, [token.Id] = KeePassFields.Password }));
        Reject(() => manager.ApplyImport(plan, false, new Dictionary<Guid, KeePassFields>
            { [first.Id] = all, [note.Id] = KeePassFields.Password }));
        if (manager.ReadValue(first.Id) != "old-password" || manager.History(first.Id).Length != 0 ||
            manager.AllTitles.Any(t => t.Name == "Fresh")) throw new Exception("Preview or invalid choice wrote changes");
        manager.ApplyImport(plan, false);
        if (manager.ReadValue(first.Id) != "old-password" || manager.History(first.Id).Length != 0)
            throw new Exception("Default merge changed a password");
        try { manager.ApplyImport(plan, false, new Dictionary<Guid, KeePassFields> { [first.Id] = KeePassFields.Password | KeePassFields.Url }); throw new Exception("Stale import accepted"); }
        catch (IOException) { }
        var next = manager.PlanImport(archive, false);
        manager.ApplyImport(next, false, new Dictionary<Guid, KeePassFields> { [first.Id] = KeePassFields.Password | KeePassFields.Url });
        manager.Lock();
        manager.Unlock("local master password");
        var old = manager.History(first.Id).Single();
        if (manager.ReadValue(first.Id) != "new-password" || manager.HistoricalValue(first.Id, old.Id, SecretField.Value) != "old-password" ||
            old.Fields is not ["Value", "Сервис / URL"] || manager.ReadValue(first.Id, SecretField.PrivateNote) != "local-note" ||
            (manager.Details(first.Id) with { Updated = details.Updated }) != (details with { Service = "https://example.org/new" }) ||
            manager.AllTitles.Single(t => t.Id == first.Id).Name != first.Name ||
            !manager.Folders.Single(f => f.Id == folder.Id).Entries.Contains(first.Id) ||
            manager.Projects.Single(p => p.Id == target.Id).Entries.Contains(first.Id) ||
            manager.ReadValue(second.Id) != "second-password" || manager.History(second.Id).Length != 0)
            throw new Exception("Password update lost data or modified an unselected entry");
        var again = manager.PlanImport(archive, false);
        if (again.KeePassUpdates[first.Id].Change.Fields != (KeePassFields.Login | KeePassFields.Note))
            throw new Exception("Should offer only remaining fields on the next import");
        manager.ApplyImport(again, true, new Dictionary<Guid, KeePassFields> {
            [first.Id] = KeePassFields.Login | KeePassFields.Note, [second.Id] = KeePassFields.Password,
            [empty.Id] = KeePassFields.Login, [note.Id] = KeePassFields.Note });
        if (manager.ReadValue(second.Id) != "other-password" || manager.History(second.Id).Length != 1 ||
            manager.History(first.Id).Length != 2 || !manager.Projects.Single(p => p.Id == target.Id).Entries.Contains(second.Id) ||
            manager.Details(first.Id) is not { Login: "remote-user", Note: "remote-note", Tags: "saved" } ||
            manager.ReadValue(empty.Id) != "keep-password" || manager.ReadValue(note.Id) != "keep-note-password" ||
            manager.Details(note.Id).Note != "never-a-password" || manager.PlanImport(archive, false).KeePassUpdates.Count != 0)
            throw new Exception("Selected fields were not applied independently");
        manager.RestoreRevision(first.Id, old.Id);
        if (manager.ReadValue(first.Id) != "old-password" || manager.History(first.Id).Length != 3 ||
            (manager.Details(first.Id) with { Updated = details.Updated }) != details)
            throw new Exception("Could not undo a KeePass field update");

        var login = new ProjectSecret(first, "") { Details = new SecretDetails { Login = "only-login", Note = "old" } };
        var incoming = login with { Details = new SecretDetails { Service = "https://example.org" } };
        var change = KeePassChange.Compare(login, incoming, [])!;
        if (change.Clears != (KeePassFields.Login | KeePassFields.Note) || change.KeepsContent(KeePassFields.Login))
            throw new Exception("Missing empty-field warning");
        Reject(() => change.Apply(login, incoming, KeePassFields.Login, DateTimeOffset.UtcNow));
        var cleared = change.Apply(login, incoming, change.Fields, DateTimeOffset.UtcNow);
        if (cleared.Details is not { Login: "", Note: "", Service: "https://example.org" } || cleared.History.Length != 1)
            throw new Exception("Explicit clearing must preserve a valid entry");

        var secure = manager.SaveEntry(new ProjectSecret(new SecretTitle(Guid.Empty, "", "Private", SecretKind.Note), "previous-text"), []);
        var noteFile = Path.Combine(sub, "note.kdbx");
        using (var db = Kp.KdbxDatabase.Create(Password))
        {
            db.RootGroup.AddEntry(new Kp.Entry { Uuid = secure.Id, Title = "Private", Notes = "updated-text" });
            db.SaveAs(noteFile);
        }
        var securePlan = manager.PlanImport(manager.ReadTransfer(noteFile, Password).Archive, false);
        if (securePlan.KeePassUpdates[secure.Id].Change.Fields != KeePassFields.NoteContent)
            throw new Exception("Protected text misclassified");
        manager.ApplyImport(securePlan, false, new Dictionary<Guid, KeePassFields> { [secure.Id] = KeePassFields.NoteContent });
        if (manager.ReadValue(secure.Id) != "updated-text" || manager.Details(secure.Id).Note.Length != 0 ||
            manager.HistoricalValue(secure.Id, manager.History(secure.Id).Single().Id, SecretField.Value) != "previous-text")
            throw new Exception("Protected note content or history lost");
        Console.WriteLine("PASS: optional KeePass field updates, selective clearing, history, metadata, bindings and rollback");
    }

    private static void CheckProjectLocations(string dir)
    {
        using var manager = new SecretManager(Path.Combine(dir, "vault.bin"));
        manager.Create(Password);
        var a = manager.SaveProject(new StudioProject(Guid.Empty, "A"));
        var b = manager.SaveProject(new StudioProject(Guid.Empty, "B"));
        var af = manager.SaveFolder(a.Id, null, "A folder");
        var bf = manager.SaveFolder(b.Id, null, "B folder");
        var title = manager.SaveEntry(new ProjectSecret(new SecretTitle(Guid.Empty, a.Name, "test"), "value"), [],
            locations: new Dictionary<Guid, Guid> { [a.Id] = af.Id, [b.Id] = bf.Id });
        manager.Lock();
        manager.Unlock(Password);
        var index = new FolderIndex(manager.Folders);
        if (manager.AllTitles.Length != 1 || manager.Projects.Any(p => !p.Entries.Contains(title.Id)) ||
            index.FolderFor(a.Id, title.Id) != af.Id || index.FolderFor(b.Id, title.Id) != bf.Id)
            throw new Exception("Shared entry lost its folders");
        manager.AddSecret(b.Name, "duplicate", "other value");
        Reject(() => manager.SaveEntry(new ProjectSecret(title with { Name = "duplicate" }, "changed"), [],
            locations: new Dictionary<Guid, Guid> { [a.Id] = af.Id, [b.Id] = Guid.Empty }));
        Reject(() => manager.SaveEntry(new ProjectSecret(title, "changed"), [],
            locations: new Dictionary<Guid, Guid> { [a.Id] = bf.Id }));
        if (manager.ReadValue(title.Id) != "value") throw new Exception("Invalid membership changed value");
        manager.SaveEntry(new ProjectSecret(title with { Project = b.Name }, "value"), [],
            locations: new Dictionary<Guid, Guid> { [b.Id] = bf.Id });
        if (manager.Folders.Single(f => f.Id == af.Id).Entries.Length != 0 ||
            manager.AllTitles.Single(t => t.Id == title.Id).Project != b.Name)
            throw new Exception("Removing primary project");
        manager.SaveEntry(new ProjectSecret(title with { Project = "" }, "value"), [],
            locations: new Dictionary<Guid, Guid>());
        if (manager.Projects.Any(p => p.Entries.Contains(title.Id)) || manager.ReadValue(title.Id) != "value")
            throw new Exception("Clearing memberships lost the entry");
        Console.WriteLine("PASS: multi-project entry, per-project folders, validation, remove and clear");
    }

    private static void Check(string dir)
    {
        CheckFieldUpdates(dir);
        CheckProjectLocations(Directory.CreateDirectory(Path.Combine(dir, "locations")).FullName);
        using var m = new SecretManager(Path.Combine(dir, "vault.bin"));
        m.Create("sample master password");
        var project = m.SaveProject(new StudioProject(Guid.Empty, "Personal"));
        var top = m.SaveFolder(project.Id, null, "Private parent");
        var child = m.SaveFolder(project.Id, top.Id, "Secret folder");
        var entry = m.SaveEntry(new ProjectSecret(new SecretTitle(Guid.Empty, project.Name, "Account"), "sample"), [], folderId: child.Id);
        var sameName = m.AddSecret(project.Name, "Account", "different");
        Reject(() => m.SaveEntry(new ProjectSecret(new SecretTitle(Guid.Empty, project.Name, "Account"), "third"), [], folderId: child.Id));
        Reject(() => m.MoveToFolder(sameName.Id, project.Id, child.Id));
        Reject(() => m.MoveToFolder(entry.Id, project.Id, null));
        if (new FolderIndex(m.Folders).FolderFor(project.Id, entry.Id) != child.Id)
            throw new Exception("Conflicting move changed the original folder");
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
        var mixed = Path.Combine(dir, "mixed.kdbx");
        using (var db = Kp.KdbxDatabase.Create(Password))
        {
            db.RootGroup.AddEntry(new Kp.Entry { Title = "Valid", Password = "sample" });
            db.RootGroup.AddEntry(new Kp.Entry { Title = "Bookmark", Url = "https://example.org" });
            db.RootGroup.AddEntry(new Kp.Entry { Title = "Empty" });
            var group = new Kp.Group { Name = "Nested" };
            group.AddEntry(new Kp.Entry { Title = "Username", UserName = "alice" });
            group.AddEntry(new Kp.Entry { Title = "Both", UserName = "bob", Url = "https://example.org/b" });
            db.RootGroup.AddGroup(group);
            group.AddEntry(new Kp.Entry { Title = " ", Password = "untitled" });
            group.AddEntry(new Kp.Entry { Title = "Note", Notes = "note text" });
            db.SaveAs(mixed);
        }
        var preview = m.ReadTransfer(mixed, Password, destination: m.ImportDestination(shared.Id, null)).Archive;
        if (preview.Secrets.Length != 6 || !preview.Secrets.Any(s => s.Title.Name == "Valid") ||
            !preview.Secrets.Any(s => s.Title.Kind == SecretKind.Note && s.Title.Name == "Note") ||
            !preview.Secrets.Any(s => s.Title.Name.StartsWith("KeePass ")))
            throw new Exception("Mixed KeePass import discarded usable entries");
        if (preview.KeePassSkipped != 1 || preview.KeePassGeneratedTitles != 1 ||
            preview.Secrets.Single(s => s.Title.Name.StartsWith("KeePass ")).Value != "untitled" ||
            preview.Secrets.Single(s => s.Title.Name == "Note").Value != "note text" ||
            m.PlanImport(preview, false).Imported != 6)
            throw new Exception("Mixed KeePass preview mismatch");
        if (preview.KeePassOmissions.Single() is not { Name: "Empty", Groups.Length: 0, Reason: KeePassSkipReason.Empty })
            throw new Exception("Missing original KeePass root location");
        Reject(() => m.PlanImport(preview, true));
        CheckPasswordless(dir, preview);
        var empty = Path.Combine(dir, "empty.kdbx");
        using (var db = Kp.KdbxDatabase.Create(Password))
        {
            var outer = new Kp.Group { Name = "Work" };
            var inner = new Kp.Group { Name = "Build / Deploy" };
            db.RootGroup.AddGroup(outer);
            outer.AddGroup(inner);
            inner.AddEntry(new Kp.Entry { Title = "", UserName = " " });
            db.SaveAs(empty);
        }
        void ExpectError(string path, string password, string message)
        {
            try { m.ReadTransfer(path, password); }
            catch (InvalidDataException ex) when (ex.Message == Ui.Text(message)) { return; }
            throw new Exception("Unexpected KeePass import success");
        }
        var blocked = m.ReadTransfer(empty, Password, keepFolders: false).Archive;
        if (blocked.KeePassOmissions.Single() is not { Name: "", Groups: ["Work", "Build / Deploy"] } ||
            blocked.ImportBlockReason(false) == null)
            throw new Exception("Lost skipped entries in a fully skipped import");
        Reject(() => m.PlanImport(blocked, false));
        Reject(() => m.PlanImport(blocked, true));
        ExpectError(mixed, "incorrect", "Не удалось открыть базу KeePass. Проверьте пароль и целостность файла. Вход с ключевым файлом не поддерживается.");
        if (m.AllTitles.Length != 1 || m.ReadValue(entry.Id) != "sample") throw new Exception("Preview modified existing data");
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
        var duplicates = m.PlanImport(flat, false).KeePassDuplicates;
        if (duplicates.Length != 3 || duplicates.Any(d => d.Reason != KeePassSkipReason.ExistingId) ||
            duplicates.Single(d => d.Id == deploy) is not { Name: "Deploy", Groups: ["Work", "Build / Deploy"] } ||
            m.PlanImport(flat, true).KeePassDuplicates.Length != 0)
            throw new Exception("Wrong duplicate reasons or source groups in flat import");
        CheckAgeDuplicates(dir, m);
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
