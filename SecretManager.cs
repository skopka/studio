using System.Text.RegularExpressions;
using System.Security.Cryptography;

namespace Skopka.Studio;

internal sealed partial class SecretManager(string path) : IDisposable
{
    private Vault? session;
    private Vault Session => session != null && !ScreenLocked ? session : throw new InvalidOperationException(Ui.Text("Контейнер заблокирован."));
    private readonly StudioPin studioPin = new(Path.Combine(Path.GetDirectoryName(path)!, "studio-pin.bin"));
    private PinVerifier? screenPin;
    private long retryAt;
    public bool HasPin => studioPin.Exists;
    internal void ConfirmStudioPin(string pin) => studioPin.Confirm(pin);
    public bool HelloEnabled => studioPin.Read()?.Hello == true;
    // Display state only. Unlocking still requires the live vault or its master password.
    private bool? knownPinSetting;
    private string PinDisplayPath => path + ".pin-state";

    // Bind the display hint to both revisions using public salts only. Never cache a PIN verifier.
    private byte[] PinDisplayId(PinVerifier pin) =>
        SHA256.HashData([.. Vault.ReadPasswordScope(path).ToByteArray(), .. pin.Salt]);

    private static bool HintUnavailable(Exception ex) =>
        ex is IOException or InvalidDataException or UnauthorizedAccessException or CryptographicException;

    private bool? ReadPinDisplay(byte[] id)
    {
        if (!File.Exists(PinDisplayPath)) return null;
        using var file = File.OpenRead(PinDisplayPath);
        if (file.Length != SHA256.HashSizeInBytes + 1) return null;
        Span<byte> data = stackalloc byte[SHA256.HashSizeInBytes + 1];
        file.ReadExactly(data);
        if (data[^1] > 1 || !data[..^1].SequenceEqual(id)) return null;
        return data[^1] == 1;
    }

    public bool? KnownSecretPinSetting
    {
        get
        {
            if (!HasPin) return false;
            if (knownPinSetting.HasValue) return knownPinSetting;
            try
            {
                return knownPinSetting = studioPin.Read() is { } pin ? ReadPinDisplay(PinDisplayId(pin)) : null;
            }
            catch (Exception ex) when (HintUnavailable(ex)) { return null; }
        }
        private set
        {
            knownPinSetting = value;
            try
            {
                if (!value.HasValue || studioPin.Read() is not { } pin) return;
                var id = PinDisplayId(pin);
                if (ReadPinDisplay(id) != value)
                    AtomicFile.Write(PinDisplayPath, [.. id, (byte)(value.Value ? 1 : 0)]);
            }
            catch (Exception ex) when (HintUnavailable(ex)) { } // Optional, never block master password access.
        }
    }

    private void RefreshPinDisplay(Vault vault)
    {
        try { KnownSecretPinSetting = Matches(vault.Pin, studioPin.Read()); }
        catch (Exception ex) when (HintUnavailable(ex)) { knownPinSetting = null; }
    }

    public bool CanConfigureSecrets { get; private set; }
    public bool UsePinForSecrets => Matches(Session.Pin, studioPin.Read());

    private static bool Matches(PinVerifier? a, PinVerifier? b) => a != null && b != null &&
        a.Salt.AsSpan().SequenceEqual(b.Salt) && CryptographicOperations.FixedTimeEquals(a.Hash, b.Hash);

    public void SetUsePinForSecrets(bool enabled)
    {
        var vault = Session;
        if (!CanConfigureSecrets) throw new InvalidOperationException(Ui.Text("Введите мастер-пароль."));
        var pin = enabled ? studioPin.Read() ?? throw new InvalidOperationException(Ui.Text("Сначала настройте PIN Studio.")) : null;
        vault.Save(vault.Library with { Pin = pin });
        KnownSecretPinSetting = enabled;
    }
    public bool ScreenLocked { get; private set; }
    public int AttemptsLeft { get; private set; }
    public bool Exists => File.Exists(path);
    public bool CanResumeVault => ScreenLocked && session != null;
    public bool CanResumeWithHello => CanResumeVault && screenPin?.Hello == true && AttemptsLeft > 0 && HelloEnabled;
    public bool IsOpen => session != null && !ScreenLocked;
    public string ReadValue(Guid id, SecretField field = SecretField.Value) => Session.Value(id, field);
    public bool HasValue(Guid id, SecretField field) => Session.HasValue(id, field);
    public string OtpCode(Guid id, Guid? revision, long counter) => Totp.Code(revision is Guid version
        ? HistoricalValue(id, version, SecretField.TotpKey) : ReadValue(id, SecretField.TotpKey), counter);
    public Dictionary<Guid, string[]> TagIndex => Session.TagIndex;
    public (HashSet<Guid> Favorites, Dictionary<Guid, CopyFields> Fields) ListMetadata => Session.ListMetadata;
    public Guid[] Favorites => [.. ListMetadata.Favorites];
    public bool ToggleFavorite(Guid id)
    {
        var library = Session.Library;
        var entry = library.Secrets.Single(e => e.Title.Id == id);
        var now = DateTimeOffset.UtcNow;
        var details = entry.Details with { Favorite = !entry.Details.Favorite, Updated = now };
        var updated = SecretRevision.Track(entry, entry with { Details = details }, now);
        Session.Save(library with { Secrets = library.Secrets.Select(e => e.Title.Id == id ? updated : e).ToArray() });
        return details.Favorite;
    }

    public SecretDetails Details(Guid id) => Session.Details(id);

    public SecretTitle ConvertCredential(Guid id, SecretKind target)
    {
        var library = Session.Library;
        var current = library.Secrets.Single(e => e.Title.Id == id);
        if (!ProjectSecret.IsCredentialChange(current.Title.Kind, target))
            throw new InvalidOperationException(Ui.Text("Недопустимый тип записи."));
        if (target == SecretKind.Token && !ProjectSecret.CanBecomeToken(current.Details.Login,
                current.TotpKey.Length > 0, current.Value.Length > 0))
            throw new InvalidOperationException(Ui.Text("Нужен пароль без логина и ключа OTP."));

        var now = DateTimeOffset.UtcNow;
        var converted = SecretRevision.Track(current, current with
        {
            Title = current.Title with { Kind = target },
            Details = current.Details with { Updated = now }
        }, now);
        Session.Save(library with { Secrets = library.Secrets.Select(e => e.Title.Id == id ? converted : e).ToArray() });
        return converted.Title;
    }

    public SecretLink[] EntryLinks => Session.Links;
    public Guid[] Related(Guid id) => Session.Links.Where(link => link.Includes(id)).Select(link => link.Other(id)).ToArray();

    public (SecretTitle Title, AgentIdentity? Key)[] SshRecords()
    {
        if (!IsOpen) return [];
        var keys = Session.SshIdentities;
        return AllTitles.Where(t => t.Kind == SecretKind.Ssh).Select(t => (t, keys.GetValueOrDefault(t.Id))).ToArray();
    }

    public async Task<SecretTitle?> ExistingKey(SecretKind kind, KeyDraft draft)
    {
        var vault = Session;
        if (vault.FindPrivateKey(kind, draft.Pair.Private) is Guid id) return AllTitles.Single(t => t.Id == id);
        if (kind != SecretKind.Ssh || AgentIdentity.Parse(draft.Pair.Public) is not { } imported) return null;
        var entries = SshRecords();
        var match = entries.FirstOrDefault(e => e.Key?.Blob == imported.Blob);
        if (match.Title != null) return match.Title;
        // Earlier versions allowed pasting SSH keys without a public half.
        foreach (var entry in entries.Where(e => e.Key == null))
        {
            if (!IsOpen || vault != Session) return null;
            var bytes = System.Text.Encoding.UTF8.GetBytes(ReadValue(entry.Title.Id));
            try
            {
                var phrase = ReadValue(entry.Title.Id, SecretField.Passphrase);
                var parsed = await SecretGenerator.Import(bytes, kind, phrase.Length == 0 ? null : phrase);
                if (parsed?.Pair.Public == draft.Pair.Public) return entry.Title;
            }
            catch (InvalidDataException) { }
            finally { CryptographicOperations.ZeroMemory(bytes); }
        }
        return null;
    }

    public SecretTitle AddSecret(string project, string name, string value) =>
        SaveEntry(new ProjectSecret(new SecretTitle(Guid.Empty, project, name), value), []);

    private static bool IsAgeKey(string key) =>
        Regex.IsMatch(key, @"\AAGE-SECRET-KEY-1[023456789ACDEFGHJKLMNPQRSTUVWXYZ]{58}\z");

    private static void CheckEntryName(Library library, FolderIndex index, SecretTitle title, StudioProject project, Guid? target)
    {
        if (library.Secrets.Any(e => e.Title.Id != title.Id &&
            e.Title.Name.Equals(title.Name, StringComparison.OrdinalIgnoreCase) &&
            project.Entries.Contains(e.Title.Id) && index.FolderFor(project.Id, e.Title.Id) == target))
            throw new InvalidOperationException(project.Name + " · " + Ui.Text(target == null
                ? "В проекте уже есть запись с таким названием." : "В папке уже есть запись с таким названием."));
    }

    public SecretTitle SaveEntry(ProjectSecret entry, IEnumerable<Guid> related, bool newAsChild = true, bool restoring = false,
        Guid? folderId = null, IReadOnlyDictionary<Guid, Guid>? locations = null)
    {
        var library = Session.Library;
        var title = entry.Title with { Name = entry.Title.Name.Trim(), Project = entry.Title.Project.Trim() };
        var existing = title.Id == Guid.Empty ? null : library.Secrets.Single(e => e.Title.Id == title.Id);
        if (existing == null) title = title with { Id = Guid.NewGuid() };
        if (entry.TotpKey.Length > 0)
        {
            if (title.Kind != SecretKind.Login) throw new InvalidDataException(Ui.Text("Недопустимый тип записи."));
            entry = entry with { TotpKey = Totp.Normalize(entry.TotpKey) };
        }
        if (title.Name.Length == 0 || !ProjectSecret.HasContent(title.Kind, entry.Value, entry.Details.Login, entry.Details.Service))
            throw new InvalidOperationException(Ui.Text(title.Kind == SecretKind.Login
                ? "Укажите название и хотя бы одно поле — логин, пароль или URL."
                : "Введите название и значение."));
        var project = library.Projects.FirstOrDefault(p => p.Named(title.Project));
        if (project == null && StudioProject.IsReserved(title.Project))
            throw new InvalidOperationException(Ui.Text("Это название используется системным фильтром."));
        if (locations != null)
        {
            if (locations.Count == 0 ? title.Project.Length != 0 : project == null || !locations.ContainsKey(project.Id))
                throw new InvalidOperationException(Ui.Text("Проект не найден."));
            var index = new FolderIndex(library.Folders);
            var byId = library.Projects.ToDictionary(p => p.Id);
            foreach (var (id, folder) in locations)
            {
                if (!byId.TryGetValue(id, out var member))
                    throw new InvalidOperationException(Ui.Text("Проект не найден."));
                Guid? target = folder == Guid.Empty ? null : folder;
                if (existing?.Title.Name == title.Name && member.Entries.Contains(title.Id) &&
                    index.FolderFor(id, title.Id) == target) continue;
                CheckEntryName(library, index, title, member, target);
            }
        }
        if ((locations == null || locations.Count == 0) &&
            (existing == null || existing.Title.Name != title.Name || existing.Title.Project != title.Project))
        {
            var index = new FolderIndex(library.Folders);
            var target = folderId == Guid.Empty ? null : folderId ?? index.FolderFor(project?.Id ?? Guid.Empty, title.Id);
            bool SameGroup(SecretTitle other) => title.Project.Length == 0 ? other.Project.Length == 0 :
                project != null && project.Entries.Contains(other.Id) && index.FolderFor(project.Id, other.Id) == target;
            if (library.Secrets.Any(e => e.Title.Id != title.Id &&
                e.Title.Name.Equals(title.Name, StringComparison.OrdinalIgnoreCase) && SameGroup(e.Title)))
                throw new InvalidOperationException(Ui.Text(target == null ? "В проекте уже есть запись с таким названием." :
                    "В папке уже есть запись с таким названием."));
        }
        title = title with { Project = project?.Name ?? title.Project };
        if (title.Kind == SecretKind.Age)
        {
            entry = entry with { Value = entry.Value.Trim() };
            if (!IsAgeKey(entry.Value)) throw new InvalidDataException(Ui.Text("Ожидается файл приватных ключей age (X25519)."));
            if (library.Secrets.Any(e => e.Title.Kind == SecretKind.Age && e.Title.Id != title.Id && e.Value == entry.Value))
                throw new InvalidOperationException(Ui.Text("Этот ключ age уже есть в контейнере."));
        }
        var now = DateTimeOffset.UtcNow;
        entry = entry with { Title = title, Details = entry.Details with
            { Created = existing == null ? now : existing.Details.Created, Updated = now, Tags = string.Join(", ", SecretTags.Parse(entry.Details.Tags)) } };
        if (existing != null)
        {
            if (title.Kind != existing.Title.Kind && !(restoring && ProjectSecret.IsCredentialChange(existing.Title.Kind, title.Kind)))
                throw new InvalidOperationException(Ui.Text("Недопустимый тип записи."));
            entry = SecretRevision.Track(existing, entry, now, restoring);
        }
        var updated = (locations == null ? library.AssignPrimary(title, existing?.Title.Project) : library) with
        {
            Secrets = [..library.Secrets.Where(e => e.Title.Id != title.Id), entry],
            Links = ReplaceLinks(library, title.Id, related, existing == null && newAsChild)
        };
        if (locations != null)
        {
            // Memberships and folder placements belong to the same encrypted save as the entry.
            var projects = library.Projects.Select(p => locations.ContainsKey(p.Id) == p.Entries.Contains(title.Id) ? p :
                p with { Entries = locations.ContainsKey(p.Id) ? [..p.Entries, title.Id] :
                    p.Entries.Where(id => id != title.Id).ToArray() }).ToArray();
            updated = updated.WithProjects(projects);
            foreach (var (id, folder) in locations)
                updated = updated.Place(title.Id, id, folder);
        }
        else if (folderId.HasValue && (folderId != Guid.Empty || title.Project.Length > 0))
        {
            var destination = updated.Projects.FirstOrDefault(p => p.Named(title.Project))
                ?? throw new InvalidOperationException(Ui.Text("Проверьте проект и папку записи."));
            updated = updated.Place(title.Id, destination.Id, folderId);
        }
        SaveWithProjects(updated);
        return title;
    }

    public bool IsChild(Guid id) => Session.Links.Any(l => l.Directed && l.First == id);
    public Guid[] ParentIds => Session.Links.Where(l => l.Directed).Select(l => l.Second).Distinct().ToArray();

    private static SecretLink[] ReplaceLinks(Library library, Guid entryId, IEnumerable<Guid> related, bool newChild = false)
    {
        var links = library.Links.Where(link => !link.Includes(entryId)).ToList();
        foreach (var id in related.Distinct())
        {
            if (id == entryId || !library.Secrets.Any(e => e.Title.Id == id))
                throw new InvalidOperationException(Ui.Text("Недопустимая связь между записями."));
            var previous = library.Links.FirstOrDefault(l => l.Includes(entryId) && l.Includes(id));
            if (previous != null) links.Add(previous);
            else
            {
                var link = newChild ? new SecretLink(entryId, id) : new SecretLink(id, entryId);
                links.Add(link with { Directed = true });
            }
        }
        return CheckLinks(links);
    }

    private static SecretLink[] CheckLinks(List<SecretLink> links)
    {
        var parents = links.Where(l => l.Directed).Select(l => l.Second).ToHashSet();
        if (links.Any(l => l.Directed && parents.Contains(l.First)))
            throw new InvalidOperationException(Ui.Text("Дочерняя запись не может иметь свои дочерние записи."));
        return links.ToArray();
    }

    public void SetLinks(Guid id, IEnumerable<Guid> related, bool asChild = false)
    {
        var library = Session.Library;
        var entry = library.Secrets.Single(e => e.Title.Id == id);
        var updated = entry with { Details = entry.Details with { Updated = DateTimeOffset.UtcNow } };
        Session.Save(library with
        {
            Secrets = library.Secrets.Select(e => e.Title.Id == id ? updated : e).ToArray(),
            Links = ReplaceLinks(library, id, related, asChild)
        });
    }

    internal string[] AttachedFiles(Guid key) => store.Catalog.Attachments
        .Where(a => Session.AttachedKey(a.Id) == key).Select(a => a.Path).ToArray();

    public void DeleteEntry(Guid id) => DeleteEntry(id, false, []);

    internal string[] DeleteEntry(Guid id, bool detach, string[] deleteFromDisk)
    {
        var library = Session.Library;
        var before = store.Catalog;
        var affected = before.Attachments.Where(a => library.FileKeys.GetValueOrDefault(a.Id) == id)
            .Select(a => a.Path).ToHashSet(ProjectStore.Paths);
        if (deleteFromDisk.Length > 0 && (!detach || !affected.SetEquals(deleteFromDisk) ||
            affected.Any(f => !Path.IsPathFullyQualified(f) || ProjectStore.Paths.Equals(Path.GetFullPath(f), Path.GetFullPath(path)) ||
                ProjectStore.Paths.Equals(Path.GetFullPath(f), Path.Combine(Path.GetDirectoryName(Path.GetFullPath(path))!, "projects.json")))))
            throw new InvalidOperationException(Ui.Text("Проверьте список файлов проекта."));
        foreach (var link in before.Attachments.Where(a => affected.Contains(a.Path)))
            library.FileKeys.Remove(link.Id);
        ProjectCatalog? next = null;
        if (affected.Count != 0)
        {
            next = before with
            {
                Attachments = before.Attachments.Select(a => affected.Contains(a.Path) ? a with { Sops = false } : a).ToArray(),
                Projects = !detach ? before.Projects : before.Projects.Select(p => p with
                    { Files = p.Files.Where(f => !affected.Contains(f)).ToArray() }).ToArray(),
                Files = before.Files.Except(deleteFromDisk, ProjectStore.Paths).ToArray(),
                Recent = before.Recent.Where(r => !deleteFromDisk.Contains(r.Path, ProjectStore.Paths)).ToArray()
            };
        }
        Session.Save(library with
            {
                Projects = library.Projects.Select(p => p with { Entries = p.Entries.Where(key => key != id).ToArray() }).ToArray(),
                Secrets = library.Secrets.Where(e => e.Title.Id != id).ToArray(),
                Links = library.Links.Where(link => !link.Includes(id)).ToArray()
            }, next);

        // Never touch disk files until the vault and project catalog have both been saved.
        if (deleteFromDisk.Length == 0) return [];
        var failed = new List<string>();
        foreach (var path in affected)
        {
            try { File.Delete(path); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            { failed.Add(path); }
        }
        return failed.ToArray();
    }

    public void Unlock(string password)
    {
        if (ScreenLocked && session != null)
        {
            try { session.Restore(password); }
            catch (IOException) { Lock(); throw; }
            FinishResume();
            CanConfigureSecrets = true;
            return;
        }
        Start(password, false, false);
        if (ScreenLocked) FinishResume();
    }
    public void ConfirmMasterPassword(string password)
    {
        Session.VerifyPassword(password);
        CanConfigureSecrets = true;
    }

    public void ChangeMasterPassword(string current, string replacement)
    {
        if (replacement.Length < 12) throw new InvalidOperationException(Ui.Text("Нужно минимум 12 символов."));
        if (replacement == current) throw new InvalidOperationException(Ui.Text("Новый пароль должен отличаться от текущего."));
        if (session == null)
        {
            using var closed = new Vault(path, current, false, projects: store);
            closed.ChangePassword(current, replacement);
            RefreshPinDisplay(closed);
            Lock();
            return;
        }
        session.ChangePassword(current, replacement);
        if (!ScreenLocked) RefreshPinDisplay(session);
        else if (knownPinSetting.HasValue) KnownSecretPinSetting = knownPinSetting;
        if (ScreenLocked) Lock();
        else CanConfigureSecrets = true;
    }

    public void Create(string password, bool replace = false)
    {
        if (password.Length < 12) throw new InvalidOperationException(Ui.Text("Нужно минимум 12 символов."));
        Start(password, true, replace);
    }

    private void Start(string password, bool create, bool replace)
    {
        if (session != null) throw new InvalidOperationException(Ui.Text("Сначала заблокируйте контейнер."));
        var opened = new Vault(path, password, create, replace, store);
        try
        {
            bool pinEnabled = false;
            if (opened.Pin is { } bound)
            {
                // PIN settings are optional. A damaged or read-only profile must still
                // allow password-based access to the vault.
                try
                {
                    var local = studioPin.Read();
                    pinEnabled = Matches(bound, local);
                    if (pinEnabled && local != null && bound.Hello != local.Hello)
                        opened.Save(opened.Library with { Pin = local });
                }
                catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException) { }
            }
            session = opened;
            KnownSecretPinSetting = pinEnabled;
        }
        catch { opened.Dispose(); throw; }
        CanConfigureSecrets = true;
        AttemptsLeft = HasPin ? 5 : 0;
    }

    public async Task<SecretTitle[]> ImportKeys(string file)
    {
        var keys = (await File.ReadAllLinesAsync(file)).Select(line => line.Trim())
            .Where(line => line.Length > 0 && !line.StartsWith('#')).ToArray();
        if (keys.Length == 0 || keys.Any(key => !IsAgeKey(key)))
            throw new InvalidDataException(Ui.Text("Ожидается файл приватных ключей age (X25519)."));
        var lib = Session.Library;
        var target = store.Catalog.SelectedProject;
        var duplicates = lib.Secrets.Where(e => e.Title.Kind == SecretKind.Age && keys.Contains(e.Value))
            .Select(e => e.Title).ToArray();
        var updated = lib.ImportAge(keys, NewEntryProject);
        foreach (var entry in updated.Secrets.Skip(lib.Secrets.Length))
            updated = updated.AssignPrimary(entry.Title, null);
        if (target != null && target != Guid.Empty)
        {
            var ids = updated.Secrets.Where(e => e.Title.Kind == SecretKind.Age && keys.Contains(e.Value)).Select(e => e.Title.Id);
            updated = updated with { Projects = updated.Projects.Select(p => p.Id == target
                ? p with { Entries = p.Entries.Union(ids).ToArray() } : p).ToArray() };
        }
        SaveWithProjects(updated);
        return duplicates;
    }

    public SecretDocument OpenFile(string file, Guid? keyId = null)
    {
        var doc = SecretDocument.Open(file);
        if (keyId is Guid id)
        {
            RequireAgeKey(id);
            var recipient = Details(id).PublicKey;
            if (recipient.Length > 0 && doc.AgeRecipients.Length > 0 && !doc.AgeRecipients.Contains(recipient))
                throw new InvalidDataException(Ui.Text("Выбранного ключа age нет среди получателей файла."));
        }
        store.RememberFile(file);
        return doc;
    }

    public Task<string> Reveal(SecretDocument document, Entry entry, Guid keyId) => document.Reveal(entry, SelectedKeys(keyId));
    public Task Save(SecretDocument document, Entry entry, string json, Guid keyId) => document.Save(entry.Path, json, SelectedKeys(keyId));

    public void Lock()
    {
        ClearBrowserGrants();
        CanConfigureSecrets = false;
        screenPin = null;
        ScreenLocked = false;
        AttemptsLeft = 0;
        session?.Dispose();
        session = null;
    }

    public void EnablePin(string pin, bool hello = false)
    {
        if (ScreenLocked || HasPin) throw new InvalidOperationException(Ui.Text("PIN Studio уже настроен."));
        studioPin.Create(pin, hello);
    }

    public void UpdatePin(string currentPin, string? newPin, bool? hello = null)
    {
        var (previous, current) = studioPin.Update(currentPin, newPin, hello);
        if (ScreenLocked && session != null)
        {
            try { session.Restore(); }
            catch { Lock(); throw; }
        }
        if (!Matches(previous, current)) KnownSecretPinSetting = false;
        if (session != null && Matches(session.Pin, previous))
        {
            try
            {
                session.Save(session.Library with { Pin = current });
                KnownSecretPinSetting = current != null;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                throw new IOException(Ui.Text("PIN Studio обновлён. Для доступа к секретам по PIN заново включите настройку контейнера."), ex);
            }
            finally { if (ScreenLocked) Lock(); }
        }
        else if (ScreenLocked) Lock();
    }

    public void LockScreen()
    {
        ClearBrowserGrants();
        if (ScreenLocked) return;
        var pin = studioPin.Read();
        var bound = session?.Pin;
        if (!Matches(bound, pin)) Lock();
        else
        {
            try { session!.Suspend(); }
            catch { Lock(); throw; }
        }
        if (pin == null) return;
        CanConfigureSecrets = false;
        screenPin = pin with { Hello = pin.Hello && (bound == null || bound.Hello) };
        ScreenLocked = true;
        AttemptsLeft = 5;
    }

    public bool Resume(string pin)
    {
        if (!ScreenLocked || screenPin is not { } verifier) return false;
        if (AttemptsLeft == 0)
        {
            if (Environment.TickCount64 < retryAt) return false;
            AttemptsLeft = 5;
        }
        if (!StudioPin.IsValid(pin)) return false;
        var candidate = StudioPin.Derive(pin, verifier.Salt);
        try
        {
            if (CryptographicOperations.FixedTimeEquals(candidate, verifier.Hash) && Matches(verifier, studioPin.Read()))
            {
                FinishResume();
                return true;
            }
            if (--AttemptsLeft == 0)
            {
                if (Exists) Lock();
                else retryAt = Environment.TickCount64 + 60_000;
            }
            return false;
        }
        finally { CryptographicOperations.ZeroMemory(candidate); }
    }

    public async Task<bool> ResumeWithHello(nint window)
    {
        var challenge = screenPin;
        if (!ScreenLocked || challenge?.Hello != true || AttemptsLeft == 0) return false;
        await WindowsHello.Verify(window, Ui.Text("Разблокируйте Skopka Studio"));
        var current = studioPin.Read();
        if (!ScreenLocked || !ReferenceEquals(challenge, screenPin) || current?.Hello != true || !Matches(challenge, current))
            return false;
        FinishResume();
        return true;
    }

    private void FinishResume()
    {
        try { session?.Restore(); }
        catch { Lock(); throw; }
        ScreenLocked = false;
        screenPin = null;
        AttemptsLeft = 5;
    }
    public void Dispose() => Lock();
}
