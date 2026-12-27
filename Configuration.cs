using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using YamlDotNet.Core;
using YamlDotNet.Core.Events;

namespace Skopka.Studio;

internal sealed partial class Configuration
{
    internal string Text { get; }
    internal JsonItem Root { get; }
    internal string Format { get; }
    internal bool Sealed { get; }
    internal string Type => Format switch { "YAML" => "yaml", ".env" => "dotenv", "INI" => "ini", _ => "json" };
    internal Dictionary<JsonItem, string> Paths { get; } = [];
    internal Dictionary<JsonItem, string> Arguments { get; } = [];
    private readonly Dictionary<JsonItem, string> scalars = [];
    private readonly Dictionary<JsonItem, JsonItem> parents = [];
    private readonly JsonItem? metadata;

    internal Configuration(string source, CancellationToken stop = default, string? syntax = null)
    {
        Text = source;
        if (source.Length > 2_000_000) throw new JsonIssue(Ui.Text("Превышен лимит дерева"), 0);
        var first = source.TrimStart();
        syntax ??= DetectFlat(source);
        if (syntax is ".env" or "INI")
        {
            Format = syntax;
            Root = ParseFlat(stop);
        }
        else if (syntax == "YAML" || syntax == null && (first.StartsWith('#') || first.StartsWith("---") ||
            (first.Length > 0 && !"{[\"'/".Contains(first[0]) && (first.Contains(':') || first.StartsWith("- ")))))
        {
            Format = "YAML";
            Root = ParseYaml(stop);
        }
        else
        {
            Root = new JsonOutline(source, stop).Parse();
            try { using var strict = JsonDocument.Parse(source, new JsonDocumentOptions { MaxDepth = 129 }); Format = "JSON"; }
            catch (Exception ex) when (ex is JsonException or ArgumentException) { Format = "JSON5"; }
        }
        if (syntax == "JSON5" && Format == "JSON") Format = "JSON5";
        metadata = Root.Children.FirstOrDefault(c => c.Name == "sops" && c.Children.Any(x => x.Name == "mac"));
        Sealed = metadata != null;
        if (metadata != null) Root.Children.Remove(metadata);
        Index(Root, "$", "");
    }

    private JsonItem ParseYaml(CancellationToken stop)
    {
        try
        {
            var parser = new Parser(new StringReader(Text));
            parser.Consume<StreamStart>();
            parser.Consume<DocumentStart>();
            int count = 0;
            JsonItem Read(string name, int depth)
            {
                stop.ThrowIfCancellationRequested();
                int start = (int)parser.Current!.Start.Index;
                if (depth > 100 || ++count > 50000) throw new JsonIssue(Ui.Text("Превышен лимит дерева"), start);
                var item = new JsonItem(name, start);
                if (parser.TryConsume<Scalar>(out var value))
                {
                    scalars[item] = value.Value;
                    if (value.Style == ScalarStyle.Plain) plainYaml.Add(item);
                    item.End = (int)value.End.Index;
                }
                else if (parser.TryConsume<MappingStart>(out _))
                {
                    item.Shape = '{';
                    while (!parser.Accept<MappingEnd>(out _))
                    {
                        var key = parser.Consume<Scalar>();
                        var child = Read(key.Value, depth + 1);
                        child.KeyStart = (int)key.Start.Index;
                        child.KeyEnd = (int)key.End.Index;
                        item.Children.Add(child);
                    }
                    item.End = (int)parser.Consume<MappingEnd>().End.Index;
                }
                else
                {
                    parser.Consume<SequenceStart>();
                    item.Shape = '[';
                    while (!parser.Accept<SequenceEnd>(out _))
                        item.Children.Add(Read(item.Children.Count.ToString(), depth + 1));
                    item.End = (int)parser.Consume<SequenceEnd>().End.Index;
                }
                // Flow end events can point at the closing delimiter rather than past it.
                if (item.Shape != 0 && start < Text.Length && Text[start] == item.Shape && item.End < Text.Length &&
                    Text[item.End] == (item.Shape == '[' ? ']' : '}')) item.End++;
                return item;
            }
            var root = Read("$", 0);
            parser.Consume<DocumentEnd>();
            parser.Consume<StreamEnd>();
            return root;
        }
        catch (YamlException ex) { throw new JsonIssue(Ui.Text("Не удалось прочитать структуру YAML."), Math.Clamp((int)ex.Start.Index, 0, Text.Length)); }
    }

    private void Index(JsonItem item, string path, string arg)
    {
        Paths[item] = path;
        Arguments[item] = arg;
        foreach (var child in item.Children)
        {
            parents[child] = item;
            var part = item.Shape == '[' ? "[" + child.Name + "]" :
                "[" + JsonSerializer.Serialize(child.Name) + "]";
            var suffix = item.Shape == '[' || child.Name.Length == 0 || child.Name.IndexOfAny(['.', '[', ']']) >= 0
                ? part : "." + child.Name;
            var prefix = Format == "INI" && item == Root && child.Shape == 0 ? "[\"DEFAULT\"]" : arg;
            Index(child, path + suffix, prefix + (item.Shape == '[' ? part : "[\"" + child.Name + "\"]"));
        }
    }

    // A user query may be a literal key. Keep canonical routes used by edits and SOPS strict.
    internal JsonItem[] SearchPath(string query)
    {
        query = query.Trim();
        if (query.Length == 0) return [];
        bool explicitPath = query == "$" || query.StartsWith("$.") || query.StartsWith("$[") || query.StartsWith('[');
        if (!explicitPath && Root.Children.FirstOrDefault(c => c.Name == query) is { } exact) return [exact];
        try
        {
            if (Root.Route(query) is { } route) return [route[^1]];
        }
        catch (Exception ex) when (ex is JsonIssue or FormatException) { }
        if (explicitPath) return [];

        // Match a literal suffix before trying dots or slashes as separators.
        JsonItem? Follow(JsonItem parent, ReadOnlySpan<char> rest)
        {
            foreach (var child in parent.Children)
                if (rest.SequenceEqual(child.Name)) return child;
            foreach (var child in parent.Children)
            {
                int n = child.Name.Length;
                if (n == 0 || n >= rest.Length || rest[n] is not ('.' or '/') ||
                    !rest.StartsWith(child.Name, StringComparison.Ordinal)) continue;
                if (Follow(child, rest[(n + 1)..]) is { } match) return match;
            }
            return null;
        }
        if (Follow(Root, query) is { } target) return [target];
        return Paths.Keys.Where(item => item != Root && item.Name == query).ToArray();
    }

    internal string Raw(JsonItem item) => Text[item.Start..item.End];
    internal NodeType FieldType(JsonItem item)
    {
        if (Flat) return NodeType.String;
        if (Encrypted(item))
        {
            var cipher = Raw(item).Trim('"', '\'');
            if (cipher.EndsWith(",type:bool]")) return NodeType.Boolean;
            return cipher.EndsWith(",type:int]") || cipher.EndsWith(",type:float]") ? NodeType.Number : NodeType.String;
        }
        if (Format == "JSON5" && Raw(item).TrimStart('+', '-') is "NaN" or "Infinity") return NodeType.Number;
        return Data(item)?.GetValueKind() switch
        {
            JsonValueKind.String => NodeType.String,
            JsonValueKind.True or JsonValueKind.False => NodeType.Boolean,
            JsonValueKind.Number => NodeType.Number,
            _ => NodeType.Null
        };
    }

    internal string EditorValue(JsonItem item, string? decrypted = null)
    {
        if (decrypted != null)
            return FieldType(item) == NodeType.String ? JsonSerializer.Deserialize<string>(decrypted)! : decrypted;
        return FieldType(item) == NodeType.String ? Data(item)!.GetValue<string>() : Raw(item);
    }

    // A damaged ciphertext invalidates the document MAC. Recover only the selected
    // scalar from a matching copy, then let SOPS authenticate it before replacement.
    internal (Configuration Document, JsonItem Field)? ReplacementSource(JsonItem item, string candidate)
    {
        if (!Encrypted(item) || string.IsNullOrEmpty(candidate) || candidate == Text) return null;
        try
        {
            var copy = new Configuration(candidate, syntax: Format);
            if (!copy.Sealed || copy.Root.Route(Paths[item])?.Last() is not { } old || !copy.Encrypted(old) ||
                !Text.AsSpan(0, item.Start).SequenceEqual(candidate.AsSpan(0, old.Start)) ||
                !Text.AsSpan(item.End).SequenceEqual(candidate.AsSpan(old.End))) return null;
            return (copy, old);
        }
        catch (JsonIssue) { return null; }
    }

    internal bool AllowsNull(JsonItem item) => !Flat && item.Shape == 0 && !Encrypted(item);

    internal string EncodeField(JsonItem item, string text, NodeType? requested = null)
    {
        var type = Flat ? NodeType.String : requested ?? FieldType(item);
        if (type == NodeType.String)
        {
            if (Flat && !Sealed)
            {
                if (text.IndexOfAny(['\n','\r']) >= 0 || Format == "INI" && text.Contains('"'))
                    throw new InvalidDataException(Ui.Text("Измените многострочное значение в исходном тексте."));
                return NewLiteral(new NodeEdit(NodeCommand.Add, Value: text));
            }
            return JsonSerializer.Serialize(text, Pretty);
        }
        text = text.Trim();
        if (type == NodeType.Boolean)
            return bool.TryParse(text, out var flag) ? (flag ? "true" : "false") :
                throw new InvalidDataException(Ui.Text("Введите true или false."));
        if (type == NodeType.Null)
        {
            if (text == "null" && AllowsNull(item)) return text;
            throw new InvalidDataException(Ui.Text("Для замены null выберите тип нового значения."));
        }
        try
        {
            using var json = JsonDocument.Parse(text);
            if (json.RootElement.ValueKind == JsonValueKind.Number) return text;
        }
        catch (JsonException) { }
        throw new InvalidDataException(Ui.Text("Введите число. Для дробной части используйте точку."));
    }

    internal bool Encrypted(JsonItem item) => Sealed && item.Shape == 0 &&
        (scalars.TryGetValue(item, out var s) ? s.StartsWith("ENC[") : Text.AsSpan(item.Start).StartsWith("\"ENC["));
    internal string Display(JsonItem item) => Encrypted(item) ? "••••••••" : item.Shape != 0 ?
        $"{item.Shape} {item.Children.Count} {(item.Shape == '[' ? ']' : '}')}" :
        Text[item.Start..Math.Min(item.End, item.Start + 140)] + (item.End - item.Start > 140 ? "…" : "");

    internal IEnumerable<JsonItem> Leaves(JsonItem item) => item.Shape == 0 ? [item] : item.Children.SelectMany(Leaves);

    internal void RequireSops()
    {
        if (Flat && (multilineEnv || !Sealed && Format == ".env" &&
            (Root.Children.Any(n => n.Name.StartsWith("sops_", StringComparison.Ordinal)) ||
             System.Text.RegularExpressions.Regex.IsMatch(Text, @"(?m)^[ \t]*(?:export[ \t]+|[A-Za-z_][A-Za-z0-9_]*[ \t]+=)"))))
            throw new InvalidDataException(Ui.Text("Для SOPS используйте строки NAME=value без export и префикса sops_. Переносы внутри значений запишите как \\n."));
        if (Format == "JSON5" || Root.Shape != '{' || Root.Children.Any(c => c.Name == "sops") ||
            Paths.Keys.Any(n => n.Shape == '{' && n.Children.Select(c => c.Name).Distinct().Count() != n.Children.Count))
            throw new InvalidDataException(Ui.Text("Для SOPS нужны уникальные ключи и формат JSON, YAML, .env или INI."));
        if (parents.Any(p => p.Value.Shape == '{' && p.Key.Name.IndexOfAny(['[', ']', '"', '\0']) >= 0))
            throw new InvalidDataException(Ui.Text("Путь к ключу не поддерживается SOPS CLI."));
    }

    internal static void CheckLocalAge(string source, string? syntax)
    {
        // Transfers can exceed the editable tree limit. Inspect just the metadata of strict JSON.
        if (syntax == "JSON")
        {
            using var json = JsonDocument.Parse(source, new JsonDocumentOptions { MaxDepth = 129 });
            var root = json.RootElement;
            if (root.ValueKind != JsonValueKind.Object ||
                root.EnumerateObject().Count(p => p.Name.Equals("sops", StringComparison.OrdinalIgnoreCase)) != 1 ||
                !root.TryGetProperty("sops", out var section)) throw VaultArchive.Invalid();
            source = "{\"sops\":" + section.GetRawText() + "}";
        }
        var doc = new Configuration(source, syntax: syntax);
        var meta = doc.metadata;
        if (meta == null || doc.Root.Children.Any(n => n.Name.Equals("sops", StringComparison.OrdinalIgnoreCase)) ||
            meta.Children.Select(n => n.Name).Distinct().Count() != meta.Children.Count) throw VaultArchive.Invalid();
        bool found = false;
        foreach (var node in meta.Children)
        {
            if (node.Name is "mac" or "lastmodified" or "version" or "mac_only_encrypted" or "unencrypted_regex"
                or "encrypted_regex" or "unencrypted_suffix" or "encrypted_suffix" or "encrypted_comment_regex"
                or "unencrypted_comment_regex" or "shamir_threshold" && node.Children.Count == 0) continue;
            if (doc.Flat && System.Text.RegularExpressions.Regex.IsMatch(node.Name, @"\Aage__list_[0-9]+__map_(recipient|enc)\z"))
            {
                found |= node.Name.EndsWith("_recipient", StringComparison.Ordinal);
                continue;
            }
            if (!doc.Flat && node.Name == "age" && node.Shape == '[' && node.Children.Count > 0 &&
                node.Children.All(k => k.Children.Any(v => v.Name == "recipient") &&
                    k.Children.All(v => v.Name is "recipient" or "enc" && v.Children.Count == 0)))
            {
                found = true;
                continue;
            }
            if (!doc.Flat && node.Name is "kms" or "gcp_kms" or "azure_kv" or "hc_vault" or "pgp" or "key_groups"
                && node.Shape == '[' && node.Children.Count == 0) continue;
            throw new InvalidDataException(Ui.Text("Поддерживаются только локальные ключи age."));
        }
        if (!found) throw VaultArchive.Invalid();
    }

    internal void RequireSingleRecipient(string recipient)
    {
        if (Flat && metadata != null && metadata.Children.Count(n => n.Name.EndsWith("__map_recipient")) == 1 &&
            metadata.Children.Any(n => n.Name == "age__list_0__map_recipient" && Raw(n) == recipient) &&
            metadata.Children.All(n => n.Name is "age__list_0__map_recipient" or "age__list_0__map_enc" or "mac" or "lastmodified" or
                "version" or "unencrypted_regex" or "encrypted_regex" or "unencrypted_suffix" or "encrypted_suffix")) return;
        var age = metadata?.Children.FirstOrDefault(c => c.Name == "age");
        if (age?.Children.Count != 1 || !age.Children[0].Children.Any(c => c.Name == "recipient" && Raw(c).Trim('"', '\'') == recipient) ||
            metadata!.Children.Any(n => n.Name is "mac_only_encrypted" or "encrypted_comment_regex" or "unencrypted_comment_regex" ||
                n.Name is ("kms" or "gcp_kms" or "azure_kv" or "hc_vault" or "pgp" or "key_groups") && n.Children.Count > 0))
            throw new InvalidDataException(Ui.Text("Для смены правил нужен файл с одним выбранным получателем age без дополнительных политик."));
    }

    internal string? OpenPattern(HashSet<string> open)
    {
        if (open.Count == 0) return null;
        // Only exempt entire named subtrees. SOPS regexes match every occurrence of the name.
        var names = new HashSet<string>();
        void Visit(JsonItem node)
        {
            if (parents.TryGetValue(node, out var parent) && parent.Shape == '{' && Leaves(node).All(l => open.Contains(Paths[l])))
            {
                names.Add(node.Name);
                return;
            }
            if (node.Shape == 0 && open.Contains(Paths[node])) throw Ambiguous();
            foreach (var child in node.Children) Visit(child);
        }
        Visit(Root);
        foreach (var (node, parent) in parents)
            if (parent.Shape == '{' && names.Contains(node.Name) && Leaves(node).Any(l => !open.Contains(Paths[l]))) throw Ambiguous();
        static string Escape(string key) => string.Concat(key.Select(c => @"\.+*?()|[]{}^$".Contains(c) ? "\\" + c : c.ToString()));
        return "^(" + string.Join("|", names.Select(Escape)) + ")$";
    }

    internal static InvalidDataException Ambiguous() => new(Ui.Text("SOPS не может изменить защиту только этого значения. Проверьте повторяющиеся ключи и элементы массива."));
}

internal sealed partial class SecretManager
{
    internal async Task<string> ReadConfiguration(Configuration doc, Guid key, JsonItem? field = null)
    {
        doc.RequireSops();
        var args = new List<string> { "decrypt", "--input-type", doc.Type, "--output-type", field == null ? doc.Type : "json" };
        if (field != null) args.AddRange(["--extract", doc.Arguments[field]]);
        var value = await SecretDocument.Run(args.ToArray(), SelectedKeys(key), doc.SopsText);
        return field != null && doc.Raw(field).Trim('"', '\'').EndsWith(",type:str]") ? JsonSerializer.Serialize(value, JsonSerializerOptions.Web) : value;
    }

    internal async Task<Dictionary<JsonItem, string>> ReadPreviewValues(Configuration doc, Guid key)
    {
        var text = await ReadConfiguration(doc, key);
        var plain = new Configuration(text, syntax: doc.Format);
        if (plain.Sealed) throw Configuration.Ambiguous();
        plain.RequireSops();
        var leaves = plain.Leaves(plain.Root).ToDictionary(n => plain.Paths[n]);
        var values = new Dictionary<JsonItem, string>();
        foreach (var node in doc.Leaves(doc.Root).Where(doc.Encrypted))
        {
            if (!leaves.TryGetValue(doc.Paths[node], out var field)) throw Configuration.Ambiguous();
            values.Add(node, plain.EditorValue(field));
        }
        return values;
    }

    internal async Task<string> ProtectConfiguration(Configuration doc, Guid key, HashSet<string> open)
    {
        doc.RequireSops();
        string? regex = doc.OpenPattern(open);
        string recipient = await Recipient(key);
        if (doc.Sealed) doc.RequireSingleRecipient(recipient);
        var source = doc.Sealed ? await ReadConfiguration(doc, key) : doc.SopsText;
        var args = new List<string> { "encrypt", "--input-type", doc.Type, "--output-type", doc.Type, "--age", recipient,
            "--filename-override", "configuration." + doc.Extension };
        if (regex != null) args.AddRange(["--unencrypted-regex", regex]);
        else args.AddRange(["--unencrypted-regex", "a^"]);
        var text = await SecretDocument.Run(args.ToArray(), new Library([], []), source);
        var result = new Configuration(text, syntax: doc.Format);
        if (!result.Sealed) throw Configuration.Ambiguous();
        var paths = result.Leaves(result.Root).Select(n => result.Paths[n]).ToHashSet();
        if (!paths.SetEquals(doc.Leaves(doc.Root).Select(n => doc.Paths[n]))) throw Configuration.Ambiguous();
        foreach (var leaf in result.Leaves(result.Root))
            if (result.Encrypted(leaf) == open.Contains(result.Paths[leaf]) &&
                result.Raw(leaf) is not ("null" or "~" or "" or "\"\"" or "''")) throw Configuration.Ambiguous();
        var verified = await ReadConfiguration(result, key);
        if (string.IsNullOrEmpty(verified)) throw Configuration.Ambiguous();
        if (doc.Flat)
        {
            var original = doc.Sealed ? new Configuration(source, syntax: doc.Format) : doc;
            var roundTrip = new Configuration(verified, syntax: doc.Format);
            if (!JsonNode.DeepEquals(JsonNode.Parse(original.ConvertTo("JSON")), JsonNode.Parse(roundTrip.ConvertTo("JSON"))))
                throw new InvalidDataException(Ui.Text("SOPS изменил значения при проверке. Проверьте кавычки и переносы строк."));
        }
        return text;
    }

    internal async Task<string> ConvertConfiguration(Configuration doc, string target, Guid key)
    {
        if (!doc.Sealed && key == Guid.Empty) return doc.ConvertTo(target);
        if (target == "JSON5") throw new InvalidDataException(Ui.Text("SOPS не поддерживает JSON5."));
        if (doc.Sealed) doc.RequireSingleRecipient(await Recipient(key));
        var plain = doc.Sealed ? new Configuration(await ReadConfiguration(doc, key), syntax: doc.Format) : doc;
        var converted = new Configuration(plain.ConvertTo(target), syntax: target);
        return await ProtectConfiguration(converted, key, []);
    }

    internal async Task<string> RecoverConfiguration(Configuration doc, Guid key, JsonItem item, string value)
    {
        doc.RequireSops();
        if (!doc.Encrypted(item)) throw Configuration.Ambiguous();
        doc.RequireSingleRecipient(await Recipient(key));

        // SOPS treats an empty scalar as empty even under encryption. Replace ONLY the
        // damaged span, retaining its key/index, other ciphertext and original policy.
        var placeholder = doc.Flat ? "" : "\"\"";
        var masked = new Configuration(doc.Text[..item.Start] + placeholder + doc.Text[item.End..], syntax: doc.Format);
        var path = Path.Combine(Path.GetTempPath(), $"studio-{Guid.NewGuid():N}.{doc.Extension}");
        var probe = Guid.NewGuid().ToString("N");
        AtomicFile.Write(path, Encoding.UTF8.GetBytes(masked.SopsText), false);
        try
        {
            // Only this disposable probe skips the old document MAC. SOPS must still
            // authenticate other ciphertext. Never pass the new secret to this command.
            await SecretDocument.Run(["set", "--ignore-mac", "--value-stdin", path, doc.Arguments[item]],
                SelectedKeys(key), JsonSerializer.Serialize(probe));
            var rebuilt = new Configuration(await File.ReadAllTextAsync(path), syntax: doc.Format);
            var leaves = rebuilt.Leaves(rebuilt.Root).ToDictionary(n => rebuilt.Arguments[n]);
            var original = doc.Leaves(doc.Root).ToArray();
            if (leaves.Count != original.Length || original.Any(n =>
                !leaves.TryGetValue(doc.Arguments[n], out var other) || doc.Encrypted(n) != rebuilt.Encrypted(other)))
                throw Configuration.Ambiguous();
            var target = leaves[doc.Arguments[item]];
            if (await ReadConfiguration(rebuilt, key, target) != JsonSerializer.Serialize(probe))
                throw Configuration.Ambiguous();
            // The real replacement uses normal MAC checking and verified decryption.
            return await EditConfiguration(rebuilt, key, target, value);
        }
        finally { File.Delete(path); }
    }

    internal async Task<string> EditConfiguration(Configuration doc, Guid key, JsonItem item, string value)
    {
        doc.RequireSops();
        // Only ciphertext is staged. SOPS receives the replacement via stdin.
        var path = Path.Combine(Path.GetTempPath(), $"studio-{Guid.NewGuid():N}.{doc.Extension}");
        AtomicFile.Write(path, Encoding.UTF8.GetBytes(doc.SopsText), false);
        try
        {
            if (doc.Flat && JsonNode.Parse(value)?.GetValueKind() != JsonValueKind.String)
                throw new InvalidDataException(Ui.Text("Введите строку JSON в двойных кавычках."));
            await SecretDocument.SetAndVerify(path, doc.Arguments[item], value, SelectedKeys(key), allowNull: doc.AllowsNull(item));
            var text = File.ReadAllText(path);
            var result = new Configuration(text, syntax: doc.Format);
            var changed = result.Root.Route(doc.Paths[item])?.Last() ?? throw Configuration.Ambiguous();
            if (result.Encrypted(changed) != doc.Encrypted(item)) throw Configuration.Ambiguous();
            return text;
        }
        finally { File.Delete(path); }
    }
}
