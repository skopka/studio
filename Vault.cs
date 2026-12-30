using System.Security.Cryptography;
using System.Text.Json;

namespace Skopka.Studio;

internal sealed partial record Library(string[] Identities, string[] Files)
{
    public ProjectSecret[] Secrets { get; init; } = [];
    public PinVerifier? Pin { get; init; }
    public SecretLink[] Links { get; init; } = [];

    public Library ImportAge(IEnumerable<string> keys, string nameOfProject)
    {
        var entries = Secrets.ToList();
        var known = entries.Where(e => e.Title.Kind == SecretKind.Age).Select(e => e.Value).ToHashSet();
        var names = entries.Where(e => e.Title.Project.Equals(nameOfProject, StringComparison.OrdinalIgnoreCase))
            .Select(e => e.Title.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        int next = 1;
        foreach (var key in keys.Where(known.Add))
        {
            string name;
            do { name = $"age #{next++}"; } while (!names.Add(name));
            var now = DateTimeOffset.UtcNow;
            entries.Add(new ProjectSecret(new SecretTitle(Guid.NewGuid(), nameOfProject, name, SecretKind.Age), key)
                { Details = new SecretDetails { Created = now, Updated = now } });
        }
        return this with { Identities = [], Secrets = entries.ToArray() };
    }
}

internal sealed record PinVerifier(byte[] Salt, byte[] Hash)
{
    public bool Hello { get; init; }
}

internal enum SecretKind { Token, Login, Ssh, Age, Note }
internal enum SecretField { Value, Passphrase, PrivateNote, TotpKey }
internal readonly record struct CopyFields(bool HasValue, bool HasLogin, bool HasService);

internal sealed record SecretLink(Guid First, Guid Second)
{
    // Directed links use First for the child and Second for the parent.
    // Older links have no direction and remain flat.
    public bool Directed { get; init; }
    public bool Includes(Guid id) => First == id || Second == id;
    public Guid Other(Guid id) => First == id ? Second : First;
}

internal sealed record SecretDetails
{
    public string Login { get; init; } = "";
    public string Service { get; init; } = "";
    public string Purpose { get; init; } = "";
    public string Scopes { get; init; } = "";
    public string Algorithm { get; init; } = "";
    public string PublicKey { get; init; } = "";
    public string Note { get; init; } = "";
    public string Tags { get; init; } = "";
    public bool Favorite { get; init; }
    public DateOnly? Expires { get; init; }
    public DateTimeOffset? Created { get; init; }
    public DateTimeOffset? Updated { get; init; }
}

internal sealed record SecretTitle(Guid Id, string Project, string Name, SecretKind Kind = SecretKind.Token)
{
    public Guid PrimaryProject { get; init; }
    public override string ToString() => Project.Length == 0 ? Name : $"{Project}  /  {Name}";
}

internal sealed record ProjectSecret(SecretTitle Title, string Value)
{
    internal static bool IsCredentialChange(SecretKind from, SecretKind to) =>
        (from, to) is (SecretKind.Login, SecretKind.Token) or (SecretKind.Token, SecretKind.Login);

    internal static bool CanBecomeToken(string login, bool hasOtp, bool hasPassword) =>
        string.IsNullOrEmpty(login) && !hasOtp && hasPassword;

    internal static bool HasContent(SecretKind kind, string? value, string? login, string? service) =>
        value is { Length: > 0 } || (value == "" && kind == SecretKind.Login &&
            (!string.IsNullOrWhiteSpace(login) || !string.IsNullOrWhiteSpace(service)));

    public SecretDetails Details { get; init; } = new();
    public SecretRevision[] History { get; init; } = [];
    public string Passphrase { get; init; } = "";
    public string PrivateNote { get; init; } = "";
    public string TotpKey { get; init; } = "";
    public override string ToString() => Title.ToString();
}

internal sealed class StudioInUseException(IOException cause)
    : IOException(Ui.Text("Другой экземпляр Skopka Studio уже запущен. Перейдите в его окно или закройте его и повторите попытку."), cause);

internal static class StudioLock
{
    public static FileStream Start(string directory)
    {
        Directory.CreateDirectory(directory);
        var instance = Acquire(Path.Combine(directory, "studio.lock"));
        try
        {
            // Earlier versions lock only the vault while it is open.
            using var probe = Acquire(Path.Combine(directory, "vault.bin.lock"));
            return instance;
        }
        catch { instance.Dispose(); throw; }
    }

    public static FileStream Acquire(string path)
    {
        try { return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
        catch (IOException ex) when (OperatingSystem.IsWindows()
            ? (ex.HResult & 0xffff) is 32 or 33
            : (OperatingSystem.IsLinux() && ex.HResult == 11) || (OperatingSystem.IsMacOS() && ex.HResult == 35)) // EWOULDBLOCK
        {
            throw new StudioInUseException(ex);
        }
    }
}

internal sealed partial class Vault : IDisposable
{
    private static readonly byte[] Header = "SKOPKA04"u8.ToArray();
    private readonly ProjectStore store;
    internal static Guid ReadPasswordScope(string path)
    {
        using var file = File.OpenRead(path);
        var header = new byte[52];
        file.ReadExactly(header);
        if (!ValidHeader(header)) throw new InvalidDataException();
        return new Guid(header.AsSpan(8, 16));
    }

    private static bool ValidHeader(byte[] data) => data.Length >= 52 &&
        (data.AsSpan(0, 8).SequenceEqual(Header) || data.AsSpan(0, 8).SequenceEqual("SKOPKA03"u8) ||
         data.AsSpan(0, 8).SequenceEqual("SKOPKA02"u8) || data.AsSpan(0, 8).SequenceEqual("SKOPKA01"u8));
    private readonly string path;
    private readonly FileStream lease;
    private SessionKey? activeKey;
    private byte[] envelope = [];
    internal object Revision => envelope;
    private byte[] salt;
    private SessionKey? suspendedKey;
    private byte[]? suspendedDigest;
    private void CheckSuspended(byte[] data)
    {
        if (suspendedKey != null && !SHA256.HashData(data).AsSpan().SequenceEqual(suspendedDigest))
            throw new IOException(Ui.Text("Контейнер изменён извне. Откройте его заново. Исходный файл сохранён."));
    }
    // Full snapshots are needed for writes. Reads project only the fields the caller needs.
    private sealed record Payload(ProjectSecret[] Secrets, PinVerifier? Pin, SecretLink[] Links,
        Dictionary<Guid, Guid[]> Memberships, Dictionary<Guid, Guid>? FileKeys = null, Dictionary<Guid, ConfigurationDraft>? Drafts = null,
        SecretFolder[]? Folders = null);

    private StudioProject[] ResolveProjects(Dictionary<Guid, Guid[]> memberships) =>
        store.Projects.Select(p => p with { Entries = memberships.GetValueOrDefault(p.Id, []) }).ToArray();

    public Library Library => activeKey == null ? new([], []) : Read(root =>
    {
        var data = root.Deserialize<Payload>()!;
        var projects = ResolveProjects(data.Memberships);
        var library = new Library([], store.Catalog.Files)
        {
            Secrets = data.Secrets, Links = data.Links, Pin = data.Pin, FileKeys = data.FileKeys ?? [], Folders = data.Folders ?? []
        };
        return library.WithProjects(projects);
    });
    public PinVerifier? Pin => Read(root => root.TryGetProperty("Pin", out var pin) ? pin.Deserialize<PinVerifier>() : null);
    public StudioProject[] Projects => Read(root => ResolveProjects(
        root.GetProperty("Memberships").Deserialize<Dictionary<Guid, Guid[]>>()!));
    public SecretFolder[] Folders => Read(root =>
        root.TryGetProperty("Folders", out var folders) && folders.ValueKind == JsonValueKind.Array
            ? FolderIndex.Restrict(folders.Deserialize<SecretFolder[]>()!,
                ResolveProjects(root.GetProperty("Memberships").Deserialize<Dictionary<Guid, Guid[]>>()!))
            : []);
    private static bool IsAge(JsonElement entry) =>
        entry.GetProperty("Title").GetProperty("Kind").GetInt32() == (int)SecretKind.Age;
    public Library SopsKeys => KeysFor(null);
    public Library KeysFor(Guid[]? entries) => Read(root => new Library(Secrets(root).Where(IsAge)
        .Where(e => entries == null || entries.Contains(e.GetProperty("Title").GetProperty("Id").GetGuid()))
        .Select(e => e.GetProperty("Value").GetString()!).ToArray(), []));
    public Dictionary<Guid, AgentIdentity?> SshIdentities => Read(root => Secrets(root)
        .Where(e => e.GetProperty("Title").GetProperty("Kind").GetInt32() == (int)SecretKind.Ssh)
        .ToDictionary(e => e.GetProperty("Title").GetProperty("Id").GetGuid(),
            e => e.GetProperty("Details").TryGetProperty("PublicKey", out var key)
                ? AgentIdentity.Parse(key.GetString() ?? "") : null));

    public Guid? FindPrivateKey(SecretKind kind, string value) => Read<Guid?>(root =>
    {
        foreach (var e in Secrets(root))
        {
            var title = e.GetProperty("Title");
            if (title.GetProperty("Kind").GetInt32() == (int)kind && e.GetProperty("Value").ValueEquals(value))
                return title.GetProperty("Id").GetGuid();
        }
        return null;
    });
    public Guid[] EntryIds => Read(root => Secrets(root)
        .Select(e => e.GetProperty("Title").GetProperty("Id").GetGuid()).ToArray());
    public Dictionary<Guid, string[]> TagIndex => Read(root => Secrets(root).ToDictionary(
        entry => entry.GetProperty("Title").GetProperty("Id").GetGuid(),
        entry => SecretTags.Parse(entry.GetProperty("Details").TryGetProperty("Tags", out var tags) ? tags.GetString() : null)));
    // The list needs field presence for its shortcuts, never the values themselves.
    public (HashSet<Guid> Favorites, Dictionary<Guid, CopyFields> Fields) ListMetadata => Read(root =>
    {
        var favorites = new HashSet<Guid>();
        var fields = new Dictionary<Guid, CopyFields>();
        foreach (var entry in Secrets(root))
        {
            var id = entry.GetProperty("Title").GetProperty("Id").GetGuid();
            var details = entry.GetProperty("Details");
            if (details.GetProperty("Favorite").GetBoolean()) favorites.Add(id);
            bool Filled(string name) => details.TryGetProperty(name, out var value) &&
                value.ValueKind == JsonValueKind.String && !value.ValueEquals("");
            fields[id] = new CopyFields(!entry.GetProperty("Value").ValueEquals(""), Filled("Login"), Filled("Service"));
        }
        return (favorites, fields);
    });
    public SecretTitle[] Titles
    {
        get
        {
            var byEntry = Library.ByEntry(Projects);
            return Read(root => Secrets(root).Select(entry =>
                Library.ResolveTitle(entry.GetProperty("Title").Deserialize<SecretTitle>()!, byEntry)).ToArray());
        }
    }
    public SecretLink[] Links => Read(root => root.GetProperty("Links").Deserialize<SecretLink[]>()!);
    private static JsonElement Entry(JsonElement root, Guid id) =>
        Secrets(root).Single(entry => entry.GetProperty("Title").GetProperty("Id").GetGuid() == id);
    public SecretDetails Details(Guid id) => Read(root => Entry(root, id).GetProperty("Details").Deserialize<SecretDetails>()!);
    // Older entries and revisions predate TotpKey.
    internal static bool HasOtp(JsonElement entry) =>
        entry.TryGetProperty(nameof(ProjectSecret.TotpKey), out var key) && !key.ValueEquals("");

    internal static string FieldValue(JsonElement entry, SecretField field) =>
        field == SecretField.TotpKey && !HasOtp(entry) ? "" : entry.GetProperty(field.ToString()).GetString()!;
    public string Value(Guid id, SecretField field) => Read(root => FieldValue(Entry(root, id), field));
    public bool HasValue(Guid id, SecretField field) => Read(root => field == SecretField.TotpKey
        ? HasOtp(Entry(root, id)) : !Entry(root, id).GetProperty(field.ToString()).ValueEquals(""));

    private static IEnumerable<JsonElement> Secrets(JsonElement root) =>
        root.TryGetProperty("Secrets", out var entries) ? entries.EnumerateArray() : [];

    private T Read<T>(Func<JsonElement, T> select)
    {
        var key = activeKey!.Recover();
        try { return Read(envelope, key, select); }
        finally { CryptographicOperations.ZeroMemory(key); }
    }

    public Vault(string path, string password, bool create, bool replace = false, ProjectStore? projects = null)
    {
        this.path = path;
        store = projects ?? new ProjectStore(path);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        lease = StudioLock.Acquire(path + ".lock");
        var key = GC.AllocateArray<byte>(32, pinned: true);
        try
        {
            if (File.Exists(path) != (!create || replace)) throw new IOException(Ui.Text("Состояние хранилища изменилось."));
            var data = create ? null : File.ReadAllBytes(path);
            if (data != null && !ValidHeader(data))
                throw new InvalidDataException(Ui.Text("Неизвестный формат хранилища."));
            salt = data == null ? RandomNumberGenerator.GetBytes(16) : data[8..24];
            Rfc2898DeriveBytes.Pbkdf2(password.AsSpan(), salt, key, 600_000, HashAlgorithmName.SHA256);
            activeKey = SessionKey.Protect(key, preferHardware: false);
            if (data == null)
            {
                var previous = replace ? File.ReadAllBytes(path) : null;
                CommitEnvelope(Encrypt(new Library([], []), key), previous);
            }
            else Load(data, key);
        }
        catch { Dispose(); throw; }
        finally { CryptographicOperations.ZeroMemory(key); }
    }

    private void Load(byte[] data, byte[] candidate)
    {
        // Persist the public catalog first. A retry merges by UUID if the vault write failed.
        if (data.Length >= 8 && !data.AsSpan(0, 8).SequenceEqual(Header))
        {
            var legacy = Read(data, candidate, root => root.Deserialize<Library>()!);
            if (!data.AsSpan(0, 8).SequenceEqual("SKOPKA03"u8))
                legacy = legacy.ImportAge(legacy.Identities, "SOPS").MigrateProjects();
            var migrated = Encrypt(store.Import(legacy), candidate);
            CommitEnvelope(migrated, data);
            return;
        }
        var updated = Read(data, candidate, root =>
        {
            _ = root.GetProperty("Secrets").GetArrayLength();
            if (!root.TryGetProperty("Pin", out var pin) || pin.ValueKind != JsonValueKind.Object ||
                !pin.TryGetProperty("Digits", out _)) return null;

            // Drop only the legacy hint, preserving drafts and unknown payload fields.
            var payload = root.EnumerateObject().ToDictionary(p => p.Name, p => p.Value);
            payload["Pin"] = JsonSerializer.SerializeToElement(pin.EnumerateObject()
                .Where(p => p.Name != "Digits").ToDictionary(p => p.Name, p => p.Value));
            return EncryptPayload(payload, candidate, salt, Header);
        });
        envelope = data;
        if (updated != null)
        {
            try { CommitEnvelope(updated, data); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Keep read-only vaults usable. Normal saves also omit the old property.
            }
        }
    }

    private static T Read<T>(byte[] data, byte[] candidate, Func<JsonElement, T> select)
    {
        if (!ValidHeader(data))
            throw new InvalidDataException(Ui.Text("Неизвестный формат хранилища."));
        return Decrypt(data, candidate, select);
    }

    private static T Decrypt<T>(byte[] data, byte[] candidate, Func<JsonElement, T> select)
    {
        var plain = GC.AllocateArray<byte>(data.Length - 52, pinned: true);
        try
        {
            using var cipher = new AesGcm(candidate, 16);
            cipher.Decrypt(data.AsSpan(24, 12), data.AsSpan(52), data.AsSpan(36, 16), plain, data.AsSpan(0, 8));
            using var document = JsonDocument.Parse(plain);
            return select(document.RootElement);
        }
        finally { CryptographicOperations.ZeroMemory(plain); }
    }

    public void Suspend()
    {
        var key = activeKey!.Recover();
        try { suspendedKey = SessionKey.Protect(key); }
        finally { CryptographicOperations.ZeroMemory(key); }
        activeKey.Dispose();
        activeKey = null;
        suspendedDigest = SHA256.HashData(envelope);
        envelope = [];
    }

    public void Restore(string? masterPassword = null)
    {
        if (suspendedKey == null) return;
        var candidate = masterPassword == null ? suspendedKey.Recover()
            : DeriveKey(masterPassword);
        try
        {
            var data = File.ReadAllBytes(path);
            CheckSuspended(data);
            Load(data, candidate);
            activeKey = SessionKey.Protect(candidate, preferHardware: false);
            suspendedKey.Dispose();
            suspendedKey = null;
        }
        finally { CryptographicOperations.ZeroMemory(candidate); }
    }

    private byte[] DeriveKey(string password) => DeriveKey(password, salt);

    private static byte[] DeriveKey(string password, ReadOnlySpan<byte> salt)
    {
        var candidate = GC.AllocateArray<byte>(32, pinned: true);
        Rfc2898DeriveBytes.Pbkdf2(password.AsSpan(), salt, candidate, 600_000, HashAlgorithmName.SHA256);
        return candidate;
    }

    public void VerifyPassword(string password)
    {
        if (!MatchesPassword(password)) throw new CryptographicException();
    }

    private bool MatchesPassword(string password)
    {
        var candidate = DeriveKey(password);
        try
        {
            var key = activeKey!.Recover();
            try { return CryptographicOperations.FixedTimeEquals(candidate, key); }
            finally { CryptographicOperations.ZeroMemory(key); }
        }
        finally { CryptographicOperations.ZeroMemory(candidate); }
    }

    public void ChangePassword(string current, string replacement)
    {
        var data = File.ReadAllBytes(path);
        CheckSuspended(data);
        if (!ValidHeader(data) || !data.AsSpan(8, 16).SequenceEqual(salt) ||
            (activeKey != null && !data.AsSpan().SequenceEqual(envelope)))
            throw new IOException(Ui.Text("Состояние хранилища изменилось."));

        var nextSalt = RandomNumberGenerator.GetBytes(16);
        var previousKey = DeriveKey(current);
        byte[]? nextKey = null;
        SessionKey? protectedKey = null;
        try
        {
            // Authenticate the current file before changing anything, even after PIN unlock.
            var updated = Read(data, previousKey, root =>
            {
                nextKey = DeriveKey(replacement, nextSalt);
                return EncryptPayload(root, nextKey, nextSalt, Header);
            });
            Decrypt(updated, nextKey!, root => root.GetProperty("Secrets").GetArrayLength());
            if (activeKey != null) protectedKey = SessionKey.Protect(nextKey!, preferHardware: false);
            CommitEnvelope(updated, data);
            salt = nextSalt;
            activeKey?.Dispose();
            activeKey = protectedKey;
            protectedKey = null;
            envelope = activeKey == null ? [] : updated;
            suspendedKey?.Dispose();
            suspendedKey = null;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(previousKey);
            if (nextKey != null) CryptographicOperations.ZeroMemory(nextKey);
            protectedKey?.Dispose();
        }
    }

    private byte[] Encrypt(Library library, byte[] key, ProjectCatalog? catalog = null)
    {
        var projects = library.Projects.ToDictionary(p => p.Name, p => p.Id, StringComparer.OrdinalIgnoreCase);
        var secrets = library.Secrets.Select(e => e with
        {
            Title = e.Title with { Project = "", PrimaryProject = projects.GetValueOrDefault(e.Title.Project) }
        }).ToArray();
        var memberships = library.Projects.Where(p => p.Entries.Length > 0).ToDictionary(p => p.Id, p => p.Entries);
        var fileKeys = (catalog ?? store.Catalog).Attachments.Where(a => library.FileKeys.TryGetValue(a.Id, out var keyId) &&
            memberships.TryGetValue(a.Project, out var entries) && entries.Contains(keyId))
            .ToDictionary(a => a.Id, a => library.FileKeys[a.Id]);
        var drafts = envelope.Length == 0 ? null : Read(envelope, key, root =>
            root.TryGetProperty("Drafts", out var saved) ? saved.Deserialize<Dictionary<Guid, ConfigurationDraft>>() : null);
        var folders = FolderIndex.Restrict(library.Folders, library.Projects);
        return EncryptPayload(new Payload(secrets, library.Pin, library.Links, memberships, fileKeys, drafts, folders), key, salt, Header);
    }

    private static byte[] EncryptPayload<T>(T payload, byte[] key, byte[] salt, byte[] header)
    {
        var plain = JsonSerializer.SerializeToUtf8Bytes(payload);
        try
        {
            var data = new byte[52 + plain.Length];
            header.CopyTo(data, 0);
            salt.CopyTo(data, 8);
            RandomNumberGenerator.Fill(data.AsSpan(24, 12));
            using var cipher = new AesGcm(key, 16);
            cipher.Encrypt(data.AsSpan(24, 12), plain, data.AsSpan(52), data.AsSpan(36, 16), header);
            return data;
        }
        finally { CryptographicOperations.ZeroMemory(plain); }
    }

    private void CheckSnapshot(byte[] expected)
    {
        if (!File.Exists(path) || new FileInfo(path).Length != expected.Length ||
            !File.ReadAllBytes(path).AsSpan().SequenceEqual(expected))
            throw new IOException(Ui.Text("Контейнер изменён извне. Файл сохранён без изменений. Перед повторным открытием можно экспортировать снимок сеанса через настройки."));
    }

    private void CommitEnvelope(byte[] next, byte[]? expected)
    {
        AtomicFile.Write(path, next, expected != null, expected == null ? null : () => CheckSnapshot(expected));
        envelope = next;
    }

    public void Save(Library library, ProjectCatalog? catalog = null)
    {
        var key = activeKey!.Recover();
        byte[] data;
        try
        {
            if (catalog != null) catalog = ProjectStore.Prepare(catalog);
            data = Encrypt(library, key, catalog);
        }
        finally { CryptographicOperations.ZeroMemory(key); }
        var previous = envelope;
        CheckSnapshot(previous);
        if (catalog == null) CommitEnvelope(data, previous);
        else store.Commit(path, previous, data, catalog, () => CommitEnvelope(data, previous));
    }

    public void Dispose()
    {
        activeKey?.Dispose();
        activeKey = null;
        envelope = [];
        suspendedKey?.Dispose();
        lease.Dispose();
    }
}
