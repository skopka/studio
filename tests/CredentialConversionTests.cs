using Skopka.Studio;

internal static class CredentialConversionTests
{
    internal static void Check(string root)
    {
        var dir = Directory.CreateDirectory(Path.Combine(root, "conversion")).FullName;
        using var manager = new SecretManager(Path.Combine(dir, "vault.bin"));
        manager.Create("disposable test password");
        var parent = manager.AddSecret("Work", "Parent", "test");
        var project = manager.Projects.Single();
        var folder = manager.SaveFolder(project.Id, null, "Folder");
        var entry = new ProjectSecret(new SecretTitle(Guid.Empty, "Work", "Example", SecretKind.Login), "")
        {
            Details = new SecretDetails { Service = "https://example.org", Tags = "tag", Favorite = true,
                Note = "note", Purpose = "test", Scopes = "read" },
            PrivateNote = "private"
        };
        var title = manager.SaveEntry(entry, [parent.Id], folderId: folder.Id);
        var id = title.Id;
        void Reject(SecretKind target)
        {
            var count = manager.History(id).Length;
            try { manager.ConvertCredential(id, target); throw new Exception("Invalid conversion accepted"); }
            catch (InvalidOperationException) { }
            if (manager.History(id).Length != count) throw new Exception("Rejected conversion created a revision");
        }
        Reject(SecretKind.Token);
        entry = entry with { Title = title, Value = "  value  " };
        manager.SaveEntry(entry with { Details = entry.Details with { Login = "user" } }, [parent.Id]);
        Reject(SecretKind.Token);
        const string otp = "GEZDGNBVGY3TQOJQGEZDGNBVGY3TQOJQ";
        manager.SaveEntry(entry with { TotpKey = otp }, [parent.Id]);
        Reject(SecretKind.Token);
        manager.SaveEntry(entry, [parent.Id]);
        Reject(SecretKind.Ssh);
        var before = manager.Details(id);
        var token = manager.ConvertCredential(id, SecretKind.Token);
        manager.Lock();
        manager.Unlock("disposable test password");
        var revision = manager.History(id).First();
        if (token.Kind != SecretKind.Token || token.Id != id || manager.ReadValue(id) != entry.Value ||
            manager.ReadValue(id, SecretField.PrivateNote) != entry.PrivateNote ||
            manager.Details(id) with { Updated = before.Updated } != before ||
            manager.Related(id).Single() != parent.Id || !manager.IsChild(id) ||
            manager.Folders.Single().Entries.Single() != id || revision.Fields is not ["Тип"] ||
            manager.Differences(id, revision.Id) is not ["Тип"])
            throw new Exception("Conversion lost metadata, history, links or placement");
        var file = Path.Combine(dir, "export.skopka");
        manager.Export(file, "archive test password", null, false, true);
        var exported = Vault.ReadExport(file, "archive test password").Secrets.Single(e => e.Title.Id == id);
        if (exported.Title.Kind != SecretKind.Token || exported.History.Any(h => h.Kind != SecretKind.Login) ||
            exported.History.Last().Value != "" || exported.History[1].TotpKey != otp)
            throw new Exception("Export lost the original login history");
        if (manager.RestoreRevision(id, exported.History[1].Id).Kind != SecretKind.Login ||
            manager.ReadValue(id, SecretField.TotpKey) != otp) throw new Exception("Wrong restored type or OTP");
        var legacy = entry with { History = [exported.History.Last() with { Kind = null }] };
        var migrated = SecretRevision.Track(legacy, legacy with { Title = token }, DateTimeOffset.UtcNow);
        if (migrated.History.Last().Kind != SecretKind.Login) throw new Exception("Legacy revision type lost");
        Console.WriteLine("PASS: credential conversion guards, metadata, history, rollback and export");
    }
}
