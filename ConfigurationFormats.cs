using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Skopka.Studio;

internal sealed partial class Configuration
{
    internal static readonly string[] Formats = ["JSON", "JSON5", "YAML", ".env", "INI"];
    internal bool Flat => Format is ".env" or "INI";
    internal string Extension => Format == ".env" ? "env" : Format.ToLowerInvariant();
    internal string SopsText
    {
        get
        {
            if (Format == ".env") return Text.ReplaceLineEndings("\n");
            if (Format != "INI" || Sealed) return Text;
            // go-ini treats # and ; inside ordinary quotes as comments. Use its literal delimiter.
            var result = new StringBuilder();
            int offset = 0;
            foreach (var leaf in Leaves(Root))
            {
                if (leaf.Start >= leaf.End || Text[leaf.Start] is not ('\'' or '"')) continue;
                string val = scalars[leaf];
                if (val.Contains('\x60')) throw CannotConvert();
                result.Append(Text, offset, leaf.Start - offset).Append('\x60').Append(val).Append('\x60');
                offset = leaf.End;
            }
            return result.Append(Text, offset, Text.Length - offset).ToString();
        }
    }
    private static readonly Regex Variable = new(@"\A[A-Za-z_][A-Za-z0-9_]*\z", RegexOptions.CultureInvariant);
    private static readonly Regex Assignment = new(@"(?m)^[ \t]*(?:export[ \t]+)?[a-zA-Z_][\w.-]*[ \t]*=");
    private static readonly Regex Section = new(@"(?m)^[ \t]*\[[^\]\r\n]+\][ \t]*(?:[;#].*)?\r?$");
    private bool multilineEnv;
    private readonly HashSet<JsonItem> plainYaml = [];

    internal static string? FileFormat(string? file)
    {
        if (file == null) return null;
        var name = Path.GetFileName(file).ToLowerInvariant();
        if (name.StartsWith(".env.") || name == ".env" || name.EndsWith(".env")) return ".env";
        return Path.GetExtension(name) switch
        {
            ".ini" => "INI", ".yaml" or ".yml" => "YAML", ".json" => "JSON", ".json5" => "JSON5", _ => null
        };
    }

    private static string? DetectFlat(string source)
    {
        if (!Assignment.IsMatch(source) && !Section.IsMatch(source)) return null;
        if (Section.IsMatch(source) && (Assignment.IsMatch(source) || source.TrimStart().StartsWith(';'))) return "INI";
        var first = source.Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.Length > 0 && l[0] is not ('#' or ';'));
        if (first == null || !Assignment.IsMatch(first)) return null;
        return Regex.IsMatch(first, @"^[A-Za-z_][\w.-]*[ \t]+=") || first.Split('=', 2)[0].Contains('.') ? "INI" : ".env";
    }

    private JsonItem ParseFlat(CancellationToken stop)
    {
        bool ini = Format == "INI";
        var root = new JsonItem("$", 0) { Shape = '{', End = Text.Length };
        var section = root;
        var names = new HashSet<string>(ini ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        var groups = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var comments = new List<string>();
        int pos = 0, count = 0;
        JsonIssue Error(int at) => new(Ui.Text("Проверьте имя, разделитель и повторяющиеся ключи."), at);
        while (pos < Text.Length)
        {
            stop.ThrowIfCancellationRequested();
            int start = pos;
            int end = Text.IndexOf('\n', pos);
            if (end < 0) end = Text.Length;
            pos = end + 1;
            if (end > start && Text[end - 1] == '\r') end--;
            var line = Text[start..end].Trim();
            if (line.Length == 0) continue;
            if (line[0] == '#' || ini && line[0] == ';') { comments.Add(line); continue; }
            if (++count > 50000) throw new JsonIssue(Ui.Text("Превышен лимит дерева"), start);
            if (ini && line[0] == '[')
            {
                var close = line.IndexOf(']');
                if (close < 2 || line[(close + 1)..].TrimStart() is { Length: > 0 } tail && tail[0] is not ('#' or ';')) throw Error(start);
                var group = line[1..close].Trim();
                if (group.Length == 0 || !groups.Add(group) || !names.Add(group)) throw Error(start);
                int groupStart = Text.IndexOf(group, Text.IndexOf('[', start) + 1, StringComparison.Ordinal);
                section = new JsonItem(group, start) { Shape = '{', End = end, KeyStart = groupStart, KeyEnd = groupStart + group.Length };
                section.Comments.AddRange(comments);
                comments.Clear();
                root.Children.Add(section);
                continue;
            }
            int eq = Text.IndexOf('=', start, end - start);
            if (eq < 0) throw Error(start);
            var key = Text[start..eq].Trim();
            if (!ini && (key.StartsWith("export ") || key.StartsWith("export\t"))) key = key[7..].TrimStart();
            if (key.Length == 0 || !ini && !Variable.IsMatch(key) ||
                !names.Add(section == root ? key : section.Name + "\0" + key)) throw Error(start);
            int from = eq + 1;
            while (from < end && char.IsWhiteSpace(Text[from])) from++;
            if (from < end && (Text[from] is '"' or '\'' || ini && Text[from] == '\x60'))
            {
                char quote = Text[from];
                int close = from + 1;
                for (; close < Text.Length && Text[close] != quote; close++)
                {
                    if (!ini && Text[close] == '\\' && quote == '"') close++;
                    else if (Text[close] == '\n')
                    {
                        if (ini) throw Error(from);
                        multilineEnv = true;
                    }
                }
                if (close >= Text.Length) throw Error(from);
                if (close >= end)
                {
                    end = Text.IndexOf('\n', close);
                    if (end < 0) end = Text.Length;
                    pos = end + 1;
                }
                var remainder = Text[(close + 1)..end].Trim();
                if (remainder.Length > 0 && remainder[0] != '#' && (!ini || remainder[0] != ';')) throw Error(close);
                if (remainder.Length > 0) comments.Add(remainder);
                end = close + 1;
            }
            else
            {
                for (int i = from; i < end; i++)
                    if (Text[i] == '#' || ini && Text[i] == ';')
                    {
                        comments.Add(Text[i..end]);
                        end = i;
                        break;
                    }
                while (end > from && char.IsWhiteSpace(Text[end - 1])) end--;
            }
            int keyStart = Text.LastIndexOf(key, eq - 1, eq - start, StringComparison.Ordinal);
            var item = new JsonItem(key, from) { End = end, KeyStart = keyStart, KeyEnd = keyStart + key.Length };
            var raw = Raw(item);
            scalars[item] = raw.Length >= 2 && (raw[0] is '"' or '\'' || ini && raw[0] == '\x60') ? raw[1..^1] : raw;
            item.Comments.AddRange(comments);
            comments.Clear();
            section.Children.Add(item);
            if (section != root) section.End = end;
        }
        if (!ini && root.Children.Any(c => c.Name == "sops_mac"))
        {
            var meta = new JsonItem("sops", 0) { Shape = '{' };
            foreach (var child in root.Children.Where(c => c.Name.StartsWith("sops_", StringComparison.Ordinal)))
                meta.Children.Add(new JsonItem(child.Name[5..], child.Start) { End = child.End });
            root.Children.RemoveAll(c => c.Name.StartsWith("sops_", StringComparison.Ordinal));
            root.Children.Add(meta);
        }
        return root;
    }

    private string StringValue(JsonItem node)
    {
        string raw = Raw(node);
        if (Format != ".env" || !raw.StartsWith('"')) return scalars[node];
        return Regex.Replace(scalars[node], @"\\(.)", m => m.Groups[1].Value switch
        {
            "n" => "\n", "r" => "\r", "t" => "\t", "\\" or "\"" or "$" or "`" => m.Groups[1].Value, _ => m.Value
        });
    }

    private JsonNode? Data(JsonItem node)
    {
        if (node.Shape == '[') return new JsonArray(node.Children.Select(Data).ToArray());
        if (node.Shape == '{')
        {
            var obj = new JsonObject();
            foreach (var child in node.Children)
                if (!obj.TryAdd(child.Name, Data(child))) throw CannotConvert();
            return obj;
        }
        if (Flat) return StringValue(node);
        if (Format == "YAML")
        {
            var s = scalars[node];
            if (!plainYaml.Contains(node)) return s;
            if (s is "" or "~" or "null" or "Null" or "NULL") return null;
            if (bool.TryParse(s, out bool b)) return b;
            if (Regex.IsMatch(s, @"^-?(?:0|[1-9][0-9]*)(?:\.[0-9]+)?(?:[eE][+-]?[0-9]+)?$")) return JsonNode.Parse(s);
            return s;
        }
        var raw = Raw(node);
        if (raw[0] is '"' or '\'') return new JsonOutline(raw).Quoted();
        if (raw[0] == '+') raw = raw[1..];
        if (raw.TrimStart('-').StartsWith("0x", StringComparison.OrdinalIgnoreCase))
        {
            var hex = System.Numerics.BigInteger.Parse("0" + raw.TrimStart('-')[2..], NumberStyles.HexNumber);
            raw = (raw.StartsWith('-') ? -hex : hex).ToString(CultureInfo.InvariantCulture);
        }
        if (raw.StartsWith('.')) raw = "0" + raw;
        if (raw.StartsWith("-.")) raw = "-0" + raw[1..];
        raw = Regex.Replace(raw, @"\.(?=[eE]|$)", ".0");
        try { return JsonNode.Parse(raw); } catch (JsonException) { throw CannotConvert(); }
    }

    private static InvalidDataException CannotConvert() => new(Ui.Text("Преобразование невозможно без потери данных. Проверьте имена, пустые коллекции и значения."));
    private static readonly JsonSerializerOptions Pretty = new() { WriteIndented = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    internal string ConvertTo(string target)
    {
        if (Sealed) throw CannotConvert();
        var data = Data(Root);
        if (target is "JSON" or "JSON5") return data?.ToJsonString(Pretty) ?? "null";
        var output = new StringBuilder();
        void Yaml(JsonNode? n, int depth)
        {
            string indent = new(' ', depth * 2);
            void Emit(string prefix, JsonNode? value)
            {
                output.Append(indent).Append(prefix);
                if (value is JsonObject { Count: > 0 } or JsonArray { Count: > 0 })
                {
                    output.AppendLine();
                    Yaml(value, depth + 1);
                }
                else output.Append(' ').AppendLine(value?.ToJsonString(Pretty) ?? "null");
            }
            if (n is JsonObject map) foreach (var kv in map) Emit(JsonSerializer.Serialize(kv.Key, Pretty) + ":", kv.Value);
            else if (n is JsonArray list) foreach (var v in list) Emit("-", v);
        }
        if (target == "YAML")
        {
            if (data is JsonObject { Count: > 0 } or JsonArray { Count: > 0 }) Yaml(data, 0);
            else output.AppendLine(data?.ToJsonString(Pretty) ?? "null");
            return output.ToString();
        }
        if (data is not JsonObject { Count: > 0 } obj || target is not (".env" or "INI")) throw CannotConvert();
        bool ini = target == "INI";
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var sections = new Dictionary<string, List<string>> { [""] = [] };
        void Flatten(JsonNode? n, string section, string name, int depth)
        {
            if (n is JsonObject { Count: 0 } or JsonArray { Count: 0 }) throw CannotConvert();
            if (n is JsonObject map)
            {
                foreach (var kv in map)
                {
                    if (ini && depth == 0 && kv.Value is JsonObject)
                    {
                        if (kv.Key.Length == 0 || kv.Key != kv.Key.Trim() || kv.Key.IndexOfAny(['[',']','\r','\n']) >= 0 ||
                            sections.Keys.Any(k => k.Equals(kv.Key, StringComparison.OrdinalIgnoreCase))) throw CannotConvert();
                        sections.Add(kv.Key, []);
                        Flatten(kv.Value, kv.Key, "", 1);
                    }
                    else Flatten(kv.Value, section, Join(name, kv.Key), depth + 1);
                }
                return;
            }
            if (n is JsonArray list)
            {
                for (int i = 0; i < list.Count; i++) Flatten(list[i], section, Join(name, i.ToString(CultureInfo.InvariantCulture)), depth + 1);
                return;
            }
            if (!names.Add(section + "\0" + name)) throw CannotConvert();
            var value = n is JsonValue scalar && scalar.TryGetValue<string>(out var s) ? s : n?.ToJsonString() ?? "null";
            if (ini)
            {
                if (value.IndexOfAny(['\r','\n','"', '\x60']) >= 0) throw CannotConvert();
                if (value != value.Trim() || value.IndexOfAny([';', '#', '\'']) >= 0) value = "\"" + value + "\"";
            }
            else if (value != value.Trim() || value.IndexOfAny([' ', '\n','\r','\t','#','"','\'','\\','$','`']) >= 0)
                value = "\"" + value.Replace("\\","\\\\").Replace("\"","\\\"").Replace("\n","\\n").Replace("\r","\\r")
                    .Replace("\t","\\t").Replace("$","\\$").Replace("`","\\`") + "\"";
            sections[section].Add(name + "=" + value);
        }
        string Join(string prefix, string key)
        {
            if (string.IsNullOrWhiteSpace(key) || key != key.Trim() || key.IndexOfAny(['\r','\n','=','[',']','#',';']) >= 0) throw CannotConvert();
            if (!ini) key = Regex.Replace(key, "[^A-Za-z0-9_]", "_");
            var result = prefix.Length == 0 ? key : prefix + (ini ? "." : "__") + key;
            if (!ini && !Variable.IsMatch(result)) result = "_" + result;
            return result;
        }
        Flatten(obj, "", "", 0);
        foreach (var (section, lines) in sections)
        {
            if (section != "") output.AppendLine("[" + section + "]");
            foreach (var line in lines) output.AppendLine(line);
        }
        var result = output.ToString();
        var check = new Configuration(result, syntax: target);
        if (check.Sealed || check.Leaves(check.Root).Count() != names.Count) throw CannotConvert();
        return result;
    }
}
