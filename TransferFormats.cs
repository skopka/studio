using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using YamlDotNet.Core;
using YamlDotNet.Core.Events;
using Row = System.Collections.Generic.Dictionary<string, string>;

namespace Skopka.Studio;

internal enum TransferFormat { Studio, Json, Yaml, Csv, Bitwarden, KeePass, Env, Sops }

internal static partial class TransferFormats
{
    internal static string Name(this TransferFormat format) => format switch
    {
        TransferFormat.Studio => "Skopka Studio (.skopka)",
        TransferFormat.KeePass => "KeePass (.kdbx)",
        TransferFormat.Env => "dotenv (.env)",
        TransferFormat.Sops => "SOPS (.sops.json · age)",
        TransferFormat.Json => "JSON",
        TransferFormat.Yaml => "YAML",
        TransferFormat.Csv => "CSV",
        TransferFormat.Bitwarden => "Bitwarden JSON",
        _ => throw new ArgumentOutOfRangeException(nameof(format))
    };

    internal static string Extension(this TransferFormat format) => format switch
    {
        TransferFormat.KeePass => "kdbx", TransferFormat.Env => "env", TransferFormat.Sops => "sops.json",
        TransferFormat.Studio => "skopka", TransferFormat.Csv => "csv", TransferFormat.Yaml => "yaml", _ => "json"
    };

    private static readonly string[] Columns = ["id", "project", "kind", "name", "login", "value", "url",
        "purpose", "scopes", "algorithm", "publicKey", "passphrase", "tags", "favorite", "expires", "note", "privateNote"];
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    private static Row ToRow(ProjectSecret entry)
    {
        var t = entry.Title;
        var d = entry.Details;
        return new()
        {
            ["id"] = t.Id.ToString(), ["project"] = t.Project, ["kind"] = t.Kind.ToString(), ["name"] = t.Name,
            ["login"] = d.Login, ["value"] = entry.Value, ["url"] = d.Service, ["purpose"] = d.Purpose,
            ["scopes"] = d.Scopes, ["algorithm"] = d.Algorithm, ["publicKey"] = d.PublicKey,
            ["passphrase"] = entry.Passphrase, ["tags"] = d.Tags, ["favorite"] = d.Favorite ? "true" : "false",
            ["expires"] = d.Expires?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) ?? "",
            ["note"] = d.Note, ["privateNote"] = entry.PrivateNote
        };
    }

    private static ProjectSecret FromRow(Row row)
    {
        if (row.Any(x => !Columns.Contains(x.Key) || x.Value == null)) throw VaultArchive.Invalid();
        string Get(string key) => row.GetValueOrDefault(key, "");
        var project = Get("project").Trim();
        if (StudioProject.IsReserved(project) || !Enum.TryParse<SecretKind>(Get("kind"), true, out var kind) ||
            !Enum.IsDefined(kind) || string.IsNullOrWhiteSpace(Get("name")) ||
            !ProjectSecret.HasContent(kind, Get("value"), Get("login"), Get("url")))
            throw VaultArchive.Invalid();
        var id = Get("id") == "" ? Guid.NewGuid() : Guid.Parse(Get("id"));
        var now = DateTimeOffset.UtcNow;
        return new ProjectSecret(new SecretTitle(id, project, Get("name").Trim(), kind), Get("value"))
        {
            PrivateNote = Get("privateNote"), Passphrase = Get("passphrase"),
            Details = new SecretDetails
            {
                Created = now, Updated = now, Login = Get("login"), Service = Get("url"), Note = Get("note"),
                Purpose = Get("purpose"), Scopes = Get("scopes"), Tags = Get("tags"), Algorithm = Get("algorithm"),
                PublicKey = Get("publicKey"), Favorite = Get("favorite") != "" && bool.Parse(Get("favorite")),
                Expires = Get("expires") == "" ? null : DateOnly.ParseExact(Get("expires"), "yyyy-MM-dd", CultureInfo.InvariantCulture)
            }
        };
    }

    internal static byte[] Encode(TransferFormat format, ProjectSecret[] entries)
    {
        if (entries.Length == 0) throw new InvalidOperationException(Ui.Text("Нет записей для экспорта."));
        var rows = entries.Select(ToRow).ToArray();
        return format switch
        {
            TransferFormat.Env => EncodeEnv(entries),
            TransferFormat.Json => JsonSerializer.SerializeToUtf8Bytes(rows, JsonOptions),
            TransferFormat.Bitwarden => EncodeBitwarden(rows),
            TransferFormat.Yaml => Utf8.GetBytes(string.Concat(rows.Select(row =>
                string.Concat(Columns.Select((key, index) => (index == 0 ? "- " : "  ") + key + ": " +
                    JsonSerializer.Serialize(row[key]) + "\n"))))),
            TransferFormat.Csv => Utf8.GetBytes(string.Join(",", Columns) + "\r\n" +
                string.Concat(rows.Select(r => string.Join(",", Columns.Select(k => CsvCell(r[k]))) + "\r\n"))),
            _ => throw VaultArchive.Invalid()
        };
    }

    // Only the flat sequence of scalar mappings written by Studio. No objects, tags or alias expansion.
    private static IEnumerable<Row> ReadYaml(string text)
    {
        var parser = new Parser(new StringReader(text));
        parser.Consume<StreamStart>();
        parser.Consume<DocumentStart>();
        parser.Consume<SequenceStart>();
        while (!parser.TryConsume<SequenceEnd>(out _))
        {
            parser.Consume<MappingStart>();
            var row = new Row();
            while (!parser.TryConsume<MappingEnd>(out _))
                row.Add(parser.Consume<Scalar>().Value, parser.Consume<Scalar>().Value);
            yield return row;
        }
        parser.Consume<DocumentEnd>();
        parser.Consume<StreamEnd>();
    }

    private static bool EscapeCsv(string value) => value.Length > 0 &&
        (value[0] is '\'' or '\t' or '\r' or '\n' || value.TrimStart().FirstOrDefault() is '=' or '+' or '-' or '@');

    private static string CsvCell(string value) =>
        "\"" + (EscapeCsv(value) ? "'" : "") + value.Replace("\"", "\"\"") + "\"";

    private static IEnumerable<Row> ReadCsv(string text)
    {
        int i = 0;
        string[]? header = null;
        while (i < text.Length)
        {
            var cells = new List<string>();
            while (true)
            {
                if (cells.Count >= Columns.Length) throw VaultArchive.Invalid();
                var cell = new StringBuilder();
                if (i < text.Length && text[i] == '"')
                {
                    i++;
                    while (true)
                    {
                        if (i >= text.Length) throw VaultArchive.Invalid();
                        if (text[i++] != '"') { cell.Append(text[i - 1]); continue; }
                        if (i >= text.Length || text[i] != '"') break;
                        cell.Append('"');
                        i++;
                    }
                }
                else
                {
                    while (i < text.Length && text[i] is not (',' or '\r' or '\n')) cell.Append(text[i++]);
                }
                var value = cell.ToString();
                cells.Add(value.StartsWith('\'') && EscapeCsv(value[1..]) ? value[1..] : value);
                if (i == text.Length || text[i] != ',') break;
                i++;
            }
            if (i < text.Length && text[i] is not ('\n' or '\r')) throw VaultArchive.Invalid();
            if (i < text.Length && text[i] == '\r') i++;
            if (i < text.Length && text[i] == '\n') i++;
            if (header == null) { header = cells.ToArray(); continue; }
            if (cells.Count != header.Length) throw VaultArchive.Invalid();
            yield return header.Zip(cells).ToDictionary(pair => pair.First, pair => pair.Second);
        }
    }

    internal static (TransferFormat Format, ProjectSecret[] Entries) Decode(byte[] data)
    {
        try
        {
            if (data.Length is 0 or > TransferZip.Limit) throw VaultArchive.Invalid();
            var text = Utf8.GetString(data).TrimStart('\uFEFF', ' ', '\t', '\r', '\n');
            TransferFormat format;
            IEnumerable<Row> rows;
            if (text.StartsWith('['))
            {
                format = TransferFormat.Json;
                rows = JsonSerializer.Deserialize<Row[]>(text)!;
            }
            else if (text.StartsWith('{'))
            {
                format = TransferFormat.Bitwarden;
                rows = ReadBitwarden(JsonNode.Parse(text)!.AsObject());
            }
            else if (text.StartsWith('-'))
            {
                format = TransferFormat.Yaml;
                rows = ReadYaml(text);
            }
            else if (IsEnv(text))
            {
                format = TransferFormat.Env;
                rows = ReadEnv(text);
            }
            else
            {
                format = TransferFormat.Csv;
                rows = ReadCsv(text);
            }
            var entries = rows.Take(50001).Select(FromRow).ToArray();
            if (entries.Length is 0 or > 50000) throw VaultArchive.Invalid();
            return (format, entries);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            throw new InvalidDataException(Ui.Text("Неподдерживаемый формат или повреждённые записи. Проверьте структуру файла."));
        }
    }

    private static byte[] EncodeBitwarden(Row[] rows)
    {
        var folders = rows.Select(r => r["project"]).Where(p => p != "").Distinct()
            .ToDictionary(p => p, _ => Guid.NewGuid().ToString());
        var items = new JsonArray();
        foreach (var r in rows)
        {
            bool login = r["kind"] == nameof(SecretKind.Login);
            bool note = r["kind"] == nameof(SecretKind.Note);
            var fields = new JsonArray();
            foreach (var key in Columns)
            {
                if (r[key] == "" || key is "name" or "id" or "favorite" or "project" ||
                    (login && key is "login" or "value" or "url") || (note ? key == "value" : key == "note")) continue;
                fields.Add(new JsonObject { ["name"] = "Studio." + key, ["value"] = r[key],
                    ["type"] = key is "value" or "passphrase" or "privateNote" ? 1 : 0 });
            }
            var item = new JsonObject
            {
                ["id"] = r["id"], ["folderId"] = folders.GetValueOrDefault(r["project"]), ["name"] = r["name"],
                ["type"] = login ? 1 : 2, ["favorite"] = bool.Parse(r["favorite"]), ["reprompt"] = 0,
                ["notes"] = note ? r["value"] : r["note"], ["fields"] = fields
            };
            if (login) item["login"] = new JsonObject
            {
                ["username"] = r["login"], ["password"] = r["value"],
                ["uris"] = r["url"] == "" ? new JsonArray() : new JsonArray(new JsonObject { ["uri"] = r["url"] })
            };
            else item["secureNote"] = new JsonObject { ["type"] = 0 };
            items.Add(item);
        }
        return JsonSerializer.SerializeToUtf8Bytes(new { encrypted = false,
            folders = folders.Select(f => new { id = f.Value, name = f.Key }), items }, JsonOptions);
    }

    private static IEnumerable<Row> ReadBitwarden(JsonObject root)
    {
        if (root["encrypted"]?.GetValue<bool>() == true) throw VaultArchive.Invalid();
        var folders = (root["folders"]?.AsArray() ?? []).ToDictionary(f => f!["id"]!.ToString(), f => f!["name"]!.ToString());
        foreach (var item in root["items"]!.AsArray())
        {
            var type = item!["type"]!.GetValue<int>();
            var row = new Row
            {
                ["id"] = item["id"]?.ToString() ?? "", ["project"] = folders.GetValueOrDefault(item["folderId"]?.ToString() ?? "", ""),
                ["name"] = item["name"]!.ToString(), ["favorite"] = item["favorite"]?.ToString() ?? "false",
                ["kind"] = type switch { 1 => "Login", 2 => "Note", 5 => "Ssh", _ => throw VaultArchive.Invalid() }
            };
            foreach (var field in item["fields"]?.AsArray() ?? [])
            {
                var name = field!["name"]?.ToString() ?? "";
                if (name.StartsWith("Studio.", StringComparison.Ordinal) && Columns.Contains(name[7..]))
                {
                    if (name == "Studio.kind" && type == 2) row["kind"] = field["value"]!.ToString();
                    else row.TryAdd(name[7..], field["value"]?.ToString() ?? "");
                }
            }
            var notes = item["notes"]?.ToString() ?? "";
            if (row["kind"] == "Note") row["value"] = notes;
            else row["note"] = notes;
            if (type == 1)
            {
                var login = item["login"]!;
                row["login"] = login["username"]?.ToString() ?? "";
                row["value"] = login["password"]?.ToString() ?? "";
                row["url"] = login["uris"]?.AsArray().FirstOrDefault()?["uri"]?.ToString() ?? "";
            }
            if (type == 5)
            {
                row["value"] = item["sshKey"]!["privateKey"]!.ToString();
                row["publicKey"] = item["sshKey"]!["publicKey"]!.ToString();
            }
            yield return row;
        }
    }
}

internal sealed partial class SecretManager
{
    internal void WriteTransfer(string destination, TransferFormat format, string? password, Guid[]? projects,
        bool related, bool history, Guid? only)
    {
        var vault = Session;
        if (format == TransferFormat.Studio)
        {
            vault.Export(destination, password ?? "", projects, related, history, only);
            return;
        }
        if (password != null) vault.CheckExportPassword(password);
        var selected = VaultArchive.Select(vault.Library, projects, related, false, only);
        if (format == TransferFormat.KeePass)
        {
            TransferFormats.WriteKeePass(destination, selected, password);
            return;
        }
        var bytes = TransferFormats.Encode(format, selected.Secrets);
        try
        {
            if (bytes.Length > TransferZip.Limit) throw new InvalidDataException(Ui.Text("Размер файла превышает 16 МБ."));
            AtomicFile.Write(destination, password == null ? bytes : TransferZip.Pack(bytes, format.Extension(), password), false);
        }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    internal (TransferFormat Format, VaultArchive Archive) ReadTransfer(string path, string? password, CancellationToken token = default, bool recovery = false, StudioProject? destination = null, bool keepFolders = true)
    {
        token.ThrowIfCancellationRequested();
        var header = TransferHeader(path);
        if (header == "studio") return (TransferFormat.Studio, RouteImport(Vault.ReadExport(path, password ?? "", recovery), destination, keepFolders));
        if (header == "kdbx")
            return (TransferFormat.KeePass, KeePassArchive(ImportSafety.ReadDatabase(path, password, token), destination, keepFolders, token));
        using var input = File.OpenRead(path);
        if (input.Length > TransferZip.Limit + 65536) throw new InvalidDataException(Ui.Text("Размер файла превышает 16 МБ."));
        byte[] bytes = new byte[(int)input.Length];
        try
        {
            input.ReadExactly(bytes);
            if (bytes.AsSpan().StartsWith("PK"u8))
            {
                var zipped = bytes;
                bytes = TransferZip.Unpack(zipped, password ?? "");
                CryptographicOperations.ZeroMemory(zipped);
            }
            token.ThrowIfCancellationRequested();
            var (format, entries) = TransferFormats.Decode(bytes);
            return (format, RouteImport(PortableArchive(entries), destination, keepFolders));
        }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    private VaultArchive KeePassArchive(TransferFormats.KeePassGroup root, StudioProject? destination, bool keepFolders, CancellationToken token)
    {
        var projects = new List<StudioProject>();
        var secrets = new List<ProjectSecret>();
        var folders = new List<SecretFolder>();
        var memberships = new Dictionary<Guid, List<Guid>>();
        var existingProjects = Projects.ToDictionary(p => p.Name, StringComparer.OrdinalIgnoreCase);
        var usedProjects = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var usedFolders = new Dictionary<(Guid, Guid?), Dictionary<string, int>>();
        static string Unique(string name, Dictionary<string, int> used, bool project = false)
        {
            name = name?.Trim() ?? "";
            if (name.Length == 0) name = "KeePass";
            if (project && StudioProject.IsReserved(name)) name += " (KeePass)";
            if (!used.ContainsKey(name)) { used.Add(name, 2); return name; }
            int n = used[name];
            string candidate;
            do { candidate = $"{name} ({n++})"; } while (used.ContainsKey(candidate));
            used[name] = n;
            used.Add(candidate, 2);
            return candidate;
        }
        StudioProject AddProject(string name)
        {
            name = Unique(name, usedProjects, true);
            existingProjects.TryGetValue(name, out var existing);
            var project = new StudioProject(existing?.Id ?? Guid.NewGuid(), name);
            projects.Add(project);
            memberships.Add(project.Id, []);
            return project;
        }
        // Preserve the source path even when importing without folders or into another project.
        var paths = new Dictionary<Guid, string[]>();
        var omissions = new List<KeePassSkip>();
        void AddEntries(TransferFormats.KeePassGroup group, StudioProject? project, string[] path)
        {
            foreach (var omitted in group.Omissions)
                omissions.Add(new(omitted.Id, omitted.Name, path, KeePassSkipReason.Empty));
            foreach (var entry in group.Entries)
            {
                token.ThrowIfCancellationRequested();
                paths[entry.Title.Id] = path;
                secrets.Add(entry with { Title = entry.Title with { Project = project?.Name ?? "", PrimaryProject = project?.Id ?? Guid.Empty } });
            }
            if (project != null)
            {
                memberships[project.Id].AddRange(group.Entries.Select(e => e.Title.Id));
            }
        }
        void AddGroup(TransferFormats.KeePassGroup group, StudioProject project, Guid? parent, string[] parentPath)
        {
            token.ThrowIfCancellationRequested();
            Guid? folder = parent;
            if (keepFolders)
            {
                var key = (project.Id, parent);
                if (!usedFolders.TryGetValue(key, out var names)) usedFolders[key] = names = new(StringComparer.OrdinalIgnoreCase);
                folder = Guid.NewGuid();
                folders.Add(new SecretFolder(folder.Value, project.Id, parent, Unique(group.Name, names))
                    { Entries = group.Entries.Select(e => e.Title.Id).ToArray() });
            }
            string[] path = [..parentPath, group.Name];
            AddEntries(group, project, path);
            foreach (var child in group.Groups) AddGroup(child, project, folder, path);
        }
        if (destination != null && destination.Id != Guid.Empty)
        {
            var project = new StudioProject(destination.Id, destination.Name, Color: destination.Color);
            projects.Add(project);
            memberships.Add(project.Id, []);
            AddEntries(root, project, []);
            foreach (var group in root.Groups) AddGroup(group, project, null, []);
        }
        else
        {
            AddEntries(root, null, []);
            foreach (var group in root.Groups)
            {
                var project = AddProject(group.Name);
                string[] path = [group.Name];
                AddEntries(group, project, path);
                foreach (var child in group.Groups) AddGroup(child, project, null, path);
            }
        }
        if (secrets.Count == 0 && omissions.Count == 0)
            throw new InvalidDataException(Ui.Text("База KeePass открыта. Вне корзины нет записей с логином, URL, паролем или заметкой."));
        var archive = new VaultArchive(projects.Select(p => p with { Entries = memberships[p.Id].ToArray() }).ToArray(), [], secrets.ToArray(), [])
        {
            Folders = folders.ToArray(),
            KeePassOmissions = omissions.ToArray(),
            KeePassPaths = paths,
            KeePassNotesAsValue = root.NotesAsValue?.ToHashSet() ?? [],
            KeePassGeneratedTitles = root.GeneratedTitles
        };
        archive.Validate();
        return archive;
    }

    private VaultArchive PortableArchive(ProjectSecret[] entries)
    {
        var existing = Projects;
        var projects = entries.Where(e => e.Title.Project.Length > 0)
            .GroupBy(e => e.Title.Project, StringComparer.OrdinalIgnoreCase)
            .Select(g => new StudioProject(existing.FirstOrDefault(p => p.Named(g.Key))?.Id ?? Guid.NewGuid(), g.Key)
                { Entries = g.Select(e => e.Title.Id).ToArray() }).ToArray();
        var archive = new VaultArchive(projects, [], entries, []);
        archive.Validate();
        return archive;
    }

    internal static string TransferHeader(string path)
    {
        using var stream = File.OpenRead(path);
        Span<byte> header = stackalloc byte[8];
        header = header[..stream.ReadAtLeast(header, header.Length, throwOnEndOfStream: false)];
        if (header.SequenceEqual(new byte[] { 3, 0xd9, 0xa2, 0x9a, 0x67, 0xfb, 0x4b, 0xb5 })) return "kdbx";
        if (stream.Length <= TransferZip.Limit && !header.StartsWith("PK"u8) && !header.SequenceEqual("SKPEX001"u8))
        {
            stream.Position = 0;
            using var reader = new StreamReader(stream);
            var text = reader.ReadToEnd();
            if (text.Contains("-----BEGIN AGE ENCRYPTED FILE-----") &&
                (text.Contains("\"sops\"") || text.Contains("sops:"))) return "sops";
        }
        return header.SequenceEqual("SKPEX001"u8) ? "studio" : header.StartsWith("PK"u8) ? "zip" : "plain";
    }
}
