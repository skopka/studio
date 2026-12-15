using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Kp = KeePassXC.Kdbx;
using Row = System.Collections.Generic.Dictionary<string, string>;

namespace Skopka.Studio;

internal static partial class TransferFormats
{
    internal static void WriteKeePass(string path, VaultArchive archive, string? password)
    {
        var entries = archive.Secrets;
        if (entries.Length == 0 || string.IsNullOrEmpty(password)) throw VaultArchive.Invalid();
        if (File.Exists(path)) throw new IOException(Ui.Text("Файл уже существует. Выберите новое имя."));
        using var db = Kp.KdbxDatabase.Create(password);
        db.RootGroup.Name = "Skopka Studio";
        var groups = new Dictionary<Guid, Kp.Group>();
        foreach (var project in archive.Projects)
        {
            var group = new Kp.Group { Name = project.Name };
            db.RootGroup.AddGroup(group);
            groups.Add(project.Id, group);
        }
        var folders = new Dictionary<Guid, Kp.Group>();
        var children = archive.Folders.ToLookup(f => (f.ProjectId, f.ParentId));
        void AddFolders(Guid projectId, Guid? parent, Kp.Group target, int depth)
        {
            foreach (var folder in children[(projectId, parent)])
            {
                if (depth > 64) throw VaultArchive.Invalid();
                var group = new Kp.Group { Name = folder.Name };
                target.AddGroup(group);
                folders.Add(folder.Id, group);
                AddFolders(projectId, folder.Id, group, depth + 1);
            }
        }
        foreach (var project in archive.Projects) AddFolders(project.Id, null, groups[project.Id], 1);
        if (folders.Count != archive.Folders.Length) throw VaultArchive.Invalid();
        var index = new FolderIndex(archive.Folders);
        var byEntry = Library.ByEntry(archive.Projects);
        foreach (var secret in entries)
        {
            var r = ToRow(secret);
            var memberships = byEntry[secret.Title.Id];
            var project = memberships.FirstOrDefault(p => p.Id == secret.Title.PrimaryProject)
                ?? memberships.FirstOrDefault(p => p.Named(secret.Title.Project))
                ?? memberships.FirstOrDefault();
            var folderId = project == null ? null : index.FolderFor(project.Id, secret.Title.Id);
            var group = folderId is Guid folder ? folders[folder] : project == null ? db.RootGroup : groups[project.Id];
            var e = new Kp.Entry
            {
                Uuid = secret.Title.Id, Title = r["name"], UserName = r["login"], Password = r["value"],
                Url = r["url"], Notes = r["note"], Tags = r["tags"]
            };
            foreach (var key in new[] { "kind", "purpose", "scopes", "algorithm", "publicKey", "passphrase", "favorite", "expires", "privateNote" })
                if (r[key].Length != 0)
                    e.Strings["Studio." + key] = new Kp.EntryString { Value = r[key], Protected = true };
            group.AddEntry(e);
        }
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".kdbx";
        try
        {
            db.SaveAs(temp);
            ImportSafety.Check(new FileInfo(temp).Length, ImportSafety.KeePassLimit);
            File.Move(temp, path, false);
        }
        finally { File.Delete(temp); }
    }

    internal sealed record KeePassOmission(Guid Id, string Name);
    internal sealed record KeePassGroup(string Name, ProjectSecret[] Entries, KeePassGroup[] Groups,
        KeePassOmission[] Omissions, int GeneratedTitles = 0, Guid[]? NotesAsValue = null);

    internal static KeePassGroup ReadKeePass(Kp.KdbxDatabase db, CancellationToken token)
    {
        int entries = 0, groups = 0, generated = 0;
        var notesAsValue = new List<Guid>();
        KeePassGroup ReadGroup(Kp.Group group, int depth)
        {
            token.ThrowIfCancellationRequested();
            if (depth > 65 || ++groups > 100001) throw VaultArchive.Invalid();
            var results = new List<ProjectSecret>();
            var omissions = new List<KeePassOmission>();
            foreach (var e in group.Entries)
            {
                token.ThrowIfCancellationRequested();
                if (++entries > 50000) throw VaultArchive.Invalid();
                bool note = e.Password.Length == 0 && e.Notes.Length > 0;
                if (!note && !ProjectSecret.HasContent(SecretKind.Login, e.Password, e.UserName, e.Url))
                {
                    omissions.Add(new(e.Uuid, e.Title));
                    continue;
                }
                var title = e.Title;
                if (string.IsNullOrWhiteSpace(title))
                {
                    // Never promote a login, URL or secret to a visible title.
                    title = "KeePass " + e.Uuid.ToString("N")[..8];
                    generated++;
                }
                var row = new Row {
                    ["id"] = e.Uuid.ToString(), ["name"] = title, ["project"] = "",
                    ["login"] = e.UserName, ["value"] = note ? e.Notes : e.Password,
                    ["url"] = e.Url, ["note"] = note ? "" : e.Notes, ["tags"] = e.Tags
                };
                foreach (var (key, field) in e.Strings)
                    if (key.StartsWith("Studio.", StringComparison.Ordinal) && Columns.Contains(key[7..]))
                        row.TryAdd(key[7..], field.Value);
                // A custom Studio.kind field must never turn notes into a replacement password.
                if (note)
                {
                    if (!row.TryGetValue("kind", out var kind) || kind == nameof(SecretKind.Login))
                        notesAsValue.Add(e.Uuid);
                    row["kind"] = "Note";
                }
                else row.TryAdd("kind", "Login");
                results.Add(FromRow(row));
            }
            return new(group.Name, results.ToArray(), group.Groups.Where(g => g.Uuid != db.Metadata.RecycleBinUuid)
                .Select(g => ReadGroup(g, depth + 1)).ToArray(), omissions.ToArray());
        }
        var root = ReadGroup(db.RootGroup, 0);
        return root with { GeneratedTitles = generated, NotesAsValue = notesAsValue.ToArray() };
    }

    private static bool IsEnv(string text) => text.StartsWith('#') ||
        Regex.IsMatch(text, @"^(?:export[ \t]+)?[a-zA-Z_][a-zA-Z_0-9]*[ \t]*=");

    private static byte[] EncodeEnv(ProjectSecret[] entries)
    {
        var result = new StringBuilder();
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var e in entries)
        {
            var name = Regex.Replace(e.Title.Name, "[^A-Za-z0-9_]+", "_");
            if (char.IsAsciiDigit(name[0])) name = "_" + name;
            if (name.All(c => c == '_')) name = "SECRET_" + e.Title.Id.ToString("N");
            if (!names.Add(name)) throw new InvalidOperationException(Ui.Text("Имена переменных .env совпадают. Переименуйте записи или выберите один проект."));
            var value = e.Value.Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("$", "\\$").Replace("`", "\\`")
                .Replace("\n", "\\n").Replace("\r", "\\r").Replace("\t", "\\t");
            result.Append(name).Append("=\"").Append(value).Append("\"\n");
        }
        return Utf8.GetBytes(result.ToString());
    }

    private static IEnumerable<Row> ReadEnv(string text)
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using var reader = new StringReader(text);
        while (reader.ReadLine() is string line)
        {
            line = line.Trim();
            if (line.Length == 0 || line.StartsWith('#')) continue;
            if (line.StartsWith("export ") || line.StartsWith("export\t")) line = line[7..].TrimStart();
            int eq = line.IndexOf('=');
            if (eq < 1) throw VaultArchive.Invalid();
            var name = line[..eq].TrimEnd();
            if (!Regex.IsMatch(name, @"^[A-Za-z_][A-Za-z0-9_]*$") || !names.Add(name)) throw VaultArchive.Invalid();
            var raw = line[(eq + 1)..].TrimStart();
            string value;
            if (raw.Length > 0 && raw[0] is '"' or '\'')
            {
                char quote = raw[0];
                var b = new StringBuilder();
                int i = 1;
                while (true)
                {
                    if (i == raw.Length)
                    {
                        raw = reader.ReadLine() ?? throw VaultArchive.Invalid();
                        i = 0;
                        b.Append('\n');
                        continue;
                    }
                    char c = raw[i++];
                    if (c == quote) break;
                    if (quote == '"' && c == '\\' && i < raw.Length)
                    {
                        char next = raw[i++];
                        b.Append(next switch { 'n' => "\n", 'r' => "\r", 't' => "\t", '\\' or '"' or '$' or '`' => next.ToString(), _ => "\\" + next });
                    }
                    else b.Append(c);
                }
                var tail = raw[i..].TrimStart();
                if (tail.Length > 0 && !tail.StartsWith('#')) throw VaultArchive.Invalid();
                value = b.ToString();
            }
            else value = raw.Split('#', 2)[0].TrimEnd();
            yield return new Row { ["kind"] = "Token", ["name"] = name, ["value"] = value };
        }
    }
}

internal static partial class TransferFormats
{
    internal static ProjectSecret[] ReadSops(string json)
    {
        var root = JsonNode.Parse(json)!.AsObject();
        if (root.Count == 1 && root["skopkaStudioV1"] is JsonArray array)
            return array.Deserialize<Row[]>()!.Select(FromRow).ToArray();
        var rows = new List<ProjectSecret>();
        var paths = new HashSet<string>();
        void Visit(JsonNode? node, string path)
        {
            if (node is JsonObject map)
                foreach (var (name, child) in map) Visit(child, path == "" ? name : path + "." + name);
            else if (node is JsonArray list)
                for (int i = 0; i < list.Count; i++) Visit(list[i], path + "." + i);
            else
            {
                if (!paths.Add(path) || rows.Count >= 50000) throw VaultArchive.Invalid();
                rows.Add(FromRow(new Row { ["kind"] = "Token", ["name"] = path,
                    ["value"] = node is JsonValue v && v.TryGetValue<string>(out var s) ? s : node?.ToJsonString() ?? "null" }));
            }
        }
        Visit(root, "");
        if (rows.Count == 0) throw VaultArchive.Invalid();
        return rows.ToArray();
    }
}

internal sealed partial class SecretManager
{
    private async Task<string> Recipient(Guid key)
    {
        var bytes = Encoding.UTF8.GetBytes(SelectedKeys(key).Identities.Single());
        try { return (await SecretGenerator.Import(bytes, SecretKind.Age))!.Pair.Public; }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    internal async Task WriteSopsTransfer(string path, Guid key, Guid[]? projects, bool related, Guid? only)
    {
        var recipient = await Recipient(key);
        var selected = VaultArchive.Select(Session.Library, projects, related, false, only);
        var data = TransferFormats.Encode(TransferFormat.Json, selected.Secrets);
        try
        {
            string json = "{\"skopkaStudioV1\":" + Encoding.UTF8.GetString(data) + "}";
            var result = await SecretDocument.Run(["encrypt", "--age", recipient, "--input-type", "json",
                "--output-type", "json", "--filename-override", "studio.json"], new Library([], []), json);
            if (!IsOpen || Encoding.UTF8.GetByteCount(result) > TransferZip.Limit) throw VaultArchive.Invalid();
            AtomicFile.Write(path, Encoding.UTF8.GetBytes(result), false);
        }
        finally { CryptographicOperations.ZeroMemory(data); }
    }

    private static (string Text, HashSet<string> Recipients) InspectTransfer(string path)
    {
        using var stream = File.OpenRead(path);
        if (stream.Length > TransferZip.Limit) throw VaultArchive.Invalid();
        using var reader = new StreamReader(stream);
        var text = reader.ReadToEnd();
        if (text.TrimStart().StartsWith('{'))
        {
            using var json = JsonDocument.Parse(text);
            var keys = json.RootElement.GetProperty("sops").GetProperty("age").EnumerateArray();
            return (text, keys.Select(k => k.GetProperty("recipient").GetString() ?? "").ToHashSet());
        }
        Configuration.CheckLocalAge(text, "YAML");
        var yaml = new YamlDotNet.RepresentationModel.YamlStream();
        yaml.Load(new StringReader(text));
        if (yaml.Documents.Count != 1 || yaml.Documents[0].RootNode["sops"] is not YamlDotNet.RepresentationModel.YamlMappingNode meta ||
            meta.Children.Any(kv => kv.Key.ToString() is ("kms" or "gcp_kms" or "azure_kv" or "hc_vault" or "pgp" or "key_groups")
                && kv.Value is not YamlDotNet.RepresentationModel.YamlSequenceNode { Children.Count: 0 }) ||
            meta["age"] is not YamlDotNet.RepresentationModel.YamlSequenceNode list) throw VaultArchive.Invalid();
        return (text, list.Children.Select(n => n["recipient"].ToString()).ToHashSet());
    }

    internal async Task<VaultArchive> ReadSopsTransfer(string path, CancellationToken token = default)
    {
        var (text, recipients) = await Task.Run(() => InspectTransfer(path), token);
        token.ThrowIfCancellationRequested();
        foreach (var key in AgeKeys)
        {
            token.ThrowIfCancellationRequested();
            var known = Details(key.Id).PublicKey;
            if (known.Length > 0 && !recipients.Contains(known)) continue;
            if (!recipients.Contains(await Recipient(key.Id))) continue;
            var json = await SecretDocument.Run(["decrypt", "--input-type", text.TrimStart().StartsWith('{') ? "json" : "yaml",
                "--output-type", "json"], SelectedKeys(key.Id), text);
            if (!IsOpen) throw VaultArchive.Invalid();
            var entries = await Task.Run(() => TransferFormats.ReadSops(json), token);
            token.ThrowIfCancellationRequested();
            if (entries.Length is 0 or > 50000) throw VaultArchive.Invalid();
            return PortableArchive(entries);
        }
        throw new InvalidDataException(Ui.Text("В выбранном проекте нет подходящего ключа age для этого файла."));
    }
}
