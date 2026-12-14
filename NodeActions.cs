using System.Text.Json;
using Avalonia.Controls;
using Avalonia.Automation;
using Avalonia.Layout;

namespace Skopka.Studio;

internal enum NodeCommand { Add, Duplicate, Template, Remove }
internal enum NodeType { String, Number, Boolean, Null, Object, Array }
internal sealed record NodeEdit(NodeCommand Command, string Name = "", NodeType Type = NodeType.String, string Value = "");

internal sealed partial class Configuration
{
    internal JsonItem ContainerFor(JsonItem item, NodeCommand command) =>
        command == NodeCommand.Add && item.Shape != 0 ? item : Parent(item) ?? throw BadMove();

    internal NodeType[] Types(JsonItem parent) => !Flat ? Enum.GetValues<NodeType>() :
        Format == "INI" && parent == Root ? [NodeType.String, NodeType.Object] : [NodeType.String];

    internal void ValidateNode(JsonItem parent, NodeEdit edit)
    {
        if (edit.Command == NodeCommand.Remove) return;
        var name = edit.Name;
        if (parent.Shape == '{' && (string.IsNullOrWhiteSpace(name) || name.IndexOfAny(['\r','\n','\0']) >= 0 ||
            parent.Children.Any(n => n.Name.Equals(name, Format == "INI" ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal)) ||
            Format == ".env" && !Variable.IsMatch(name) ||
            Format == "INI" && (name.Trim() != name || name.IndexOfAny(['=','#',';','[',']']) >= 0)))
            throw new InvalidDataException(Ui.Text("Введите уникальное имя поля."));
        if (edit.Command != NodeCommand.Add) return;
        if (!Types(parent).Contains(edit.Type)) throw BadMove();
        if (edit.Type == NodeType.Number)
        {
            try
            {
                using var json = JsonDocument.Parse(edit.Value);
                if (json.RootElement.ValueKind == JsonValueKind.Number) return;
            }
            catch (JsonException) { }
            throw new InvalidDataException(Ui.Text("Введите число. Для дробной части используйте точку."));
        }
        if (Flat && (edit.Value.IndexOfAny(['\n','\r']) >= 0 || Format == "INI" && edit.Value.Contains('"')))
            throw new InvalidDataException(Ui.Text("Проверьте значение поля."));
    }

    private string NewLiteral(NodeEdit edit)
    {
        if (Flat)
        {
            if (Format == "INI") return "\"" + edit.Value + "\"";
            return JsonSerializer.Serialize(edit.Value, Pretty);
        }
        return edit.Type switch
        {
            NodeType.Number => edit.Value.Trim(),
            NodeType.Boolean => edit.Value == "true" ? "true" : "false",
            NodeType.Null => "null",
            NodeType.Array => "[]",
            NodeType.Object => "{}",
            _ => JsonSerializer.Serialize(edit.Value, Pretty)
        };
    }

    // Rebuild templates from names and shapes only. Source comments may contain sensitive values.
    private string Template(JsonItem item)
    {
        if (item.Shape == '[') return "[" + string.Join(", ", item.Children.Select(Template)) + "]";
        if (item.Shape == '{') return "{" + string.Join(", ", item.Children.Select(c =>
            JsonSerializer.Serialize(c.Name, Pretty) + ": " + Template(c))) + "}";
        if (Flat) return "\"\"";
        if (Format == "YAML" && !plainYaml.Contains(item)) return "\"\"";
        var token = Raw(item).Trim();
        if (token == "null" || Format == "YAML" && (token is "" or "~" || token.Equals("null", StringComparison.OrdinalIgnoreCase))) return "null";
        if (bool.TryParse(token, out _)) return "false";
        if (token.StartsWith('"') || token.StartsWith('\'')) return "\"\"";
        return Format != "YAML" || double.TryParse(token, System.Globalization.NumberStyles.Float,
            System.Globalization.CultureInfo.InvariantCulture, out _) ? "0" : "\"\"";
    }

    internal (Configuration Result, string Path, HashSet<string> Open) EditChildren(
        JsonItem item, NodeEdit edit, HashSet<string> open)
    {
        if (Sealed) throw BadMove();
        var parent = ContainerFor(item, edit.Command);
        ValidateNode(parent, edit);
        bool remove = edit.Command == NodeCommand.Remove;
        bool clone = edit.Command is NodeCommand.Duplicate or NodeCommand.Template;
        bool section = Format == "INI" && (clone ? item.Shape == '{' : edit.Type == NodeType.Object);
        int index = remove ? parent.Children.IndexOf(item) : item == parent ? parent.Children.Count : parent.Children.IndexOf(item) + 1;
        if (!remove && Format == "INI" && parent == Root && !section)
            index = Math.Min(index, parent.Children.TakeWhile(c => c.Shape == 0).Count());
        bool flow = !Flat && (Format != "YAML" || Text[parent.Start] == parent.Shape);
        var literal = edit.Command switch
        {
            NodeCommand.Add => NewLiteral(edit),
            NodeCommand.Template when !section => Template(item),
            NodeCommand.Duplicate when !section => Raw(item).TrimEnd(),
            _ => ""
        };
        string text;
        if (flow && Format == "YAML")
        {
            var values = parent.Children.Select(c => Text[c.KeyStart..c.End]).ToList();
            if (remove) values.RemoveAt(index);
            else values.Insert(index, (parent.Shape == '{' ? JsonSerializer.Serialize(edit.Name, Pretty) + ": " : "") + literal);
            text = Text[..(parent.Start + 1)] + string.Join(", ", values) + Text[(parent.End - 1)..];
        }
        else if (flow)
        {
            var list = parent.Children.ToList();
            var added = new JsonItem(edit.Name, 0);
            if (remove) list.RemoveAt(index); else list.Insert(index, added);
            text = MoveJson(parent, parent, list, list, added, literal);
        }
        else text = EditLines(parent, item, edit, index, section, literal);

        var result = new Configuration(text, syntax: Format);
        if (result.Sealed) throw BadMove();
        var destination = result.Root.Route(Paths[parent])?.Last() ?? throw BadMove();
        var mapped = new HashSet<string>();
        // Map by sibling position, not old array paths. Removing index 0 must not transfer its policy to index 1.
        void Check(JsonItem old, JsonItem next, bool copy = false)
        {
            if (old.Shape != next.Shape) throw BadMove();
            if (old.Shape == 0)
            {
                if (!copy || edit.Command == NodeCommand.Duplicate)
                {
                    if (Format == "YAML" ? scalars[old] != result.scalars[next] || plainYaml.Contains(old) != result.plainYaml.Contains(next)
                        : Raw(old) != result.Raw(next)) throw BadMove();
                }
                if (open.Contains(Paths[old])) mapped.Add(result.Paths[next]);
                return;
            }
            bool affected = old == parent && !copy;
            if (next.Children.Count != old.Children.Count + (affected ? remove ? -1 : 1 : 0)) throw BadMove();
            for (int i = 0; i < old.Children.Count; i++)
            {
                if (affected && remove && i == index) continue;
                int j = affected && i >= index ? i + (remove ? -1 : 1) : i;
                var a = old.Children[i];
                var b = next.Children[j];
                if (old.Shape == '{' && a.Name != b.Name) throw BadMove();
                Check(a, b, copy);
            }
        }
        Check(Root, result.Root);
        if (remove) return (result, result.Paths[destination], mapped);
        var inserted = destination.Children[index];
        if (parent.Shape == '{' && inserted.Name != edit.Name) throw BadMove();
        if (clone) Check(item, inserted, true);
        else if (inserted.Shape != (edit.Type == NodeType.Object ? '{' : edit.Type == NodeType.Array ? '[' : 0)) throw BadMove();
        return (result, result.Paths[inserted], mapped);
    }

    private string EditLines(JsonItem parent, JsonItem item, NodeEdit edit, int index, bool section, string literal)
    {
        var nl = Text.Contains("\r\n") ? "\r\n" : "\n";
        int Start(JsonItem node)
        {
            int p = Math.Min(node.KeyStart, node.Start);
            return p == 0 ? 0 : Text.LastIndexOf('\n', p - 1) + 1;
        }
        int End(JsonItem node)
        {
            if (node.Children.Count > 0) return End(node.Children[^1]);
            if (node.End > node.Start && Text[node.End - 1] == '\n') return node.End;
            int p = Text.IndexOf('\n', node.End);
            return p == -1 ? Text.Length : p + 1;
        }
        string Indent(JsonItem node)
        {
            int start = Start(node);
            return new string(' ', Text.AsSpan(start).Length - Text.AsSpan(start).TrimStart(' ').Length);
        }
        if (edit.Command == NodeCommand.Remove)
        {
            int start = Start(item);
            var prefix = Text[start..item.KeyStart];
            if (!Flat && parent.Shape == '{' && prefix.Trim() == "-")
            {
                // In "- key: value" the dash belongs to the sequence, not to the first field.
                var replacement = parent.Children.Count == 1 ? prefix + "{}" : prefix.TrimEnd();
                return Text[..start] + replacement + nl + Text[End(item)..];
            }
            var empty = !Flat && parent.Children.Count == 1 ? Indent(item) + (parent.Shape == '[' ? "[]" : "{}") + nl : "";
            return Text[..start] + empty + Text[End(item)..];
        }
        int insert = index > 0 ? End(parent.Children[index - 1]) : parent.Children.Count > 0 ? Start(parent.Children[0])
            : parent == Root ? Text.Length : End(parent);
        string block;
        if (section)
        {
            block = "[" + edit.Name + "]";
            if (edit.Command != NodeCommand.Add)
                foreach (var child in item.Children)
                    block += nl + child.Name + "=" + (edit.Command == NodeCommand.Template ? "\"\"" : Raw(child));
        }
        else if (Flat) block = edit.Name + "=" + literal;
        else
        {
            var first = parent.Children[0];
            var indent = parent.Shape == '{' ? new string(' ', first.KeyStart - Start(first)) : Indent(first);
            var prefix = parent.Shape == '[' ? "- " : JsonSerializer.Serialize(edit.Name, Pretty) + ": ";
            if (edit.Command == NodeCommand.Duplicate)
            {
                block = Text[Start(item)..End(item)].TrimEnd('\r','\n');
                if (parent.Shape == '{')
                    block = indent + JsonSerializer.Serialize(edit.Name, Pretty) + block[(item.KeyEnd - Start(item))..];
            }
            else block = indent + prefix + literal;
        }
        return Text[..insert] + (insert > 0 && Text[insert - 1] != '\n' ? nl : "") + block + nl + Text[insert..];
    }
}

internal sealed partial class StudioWindow
{
    private const string AddNodePath = "M11 4H13V11H20V13H13V20H11V13H4V11H11Z";
    private static string NodeLabel(NodeCommand command) => Ui.Text(command switch
    {
        NodeCommand.Add => "Добавить узел",
        NodeCommand.Remove => "Удалить узел",
        NodeCommand.Template => "Копировать без значений",
        _ => "Копировать со значениями"
    });

    private async Task<NodeEdit?> NodeDialog(Configuration doc, JsonItem item, NodeCommand command)
    {
        if (command == NodeCommand.Remove)
        {
            var prompt = doc.Paths[item] + "\n\n" + Ui.Text("Удалить узел и всё его содержимое?");
            return await ConfirmDiscard(message: prompt, title: NodeLabel(command)) ? new NodeEdit(command) : null;
        }
        var parent = doc.ContainerFor(item, command);
        bool named = parent.Shape == '{';
        bool clone = command is NodeCommand.Template or NodeCommand.Duplicate;
        if (!named && clone) return new NodeEdit(command);
        var name = new TextBox();
        if (clone)
        {
            var existing = parent.Children.Select(n => n.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var proposed = item.Name + "_copy";
            for (int i = 2; existing.Contains(proposed); i++) proposed = item.Name + "_copy" + i;
            name.Text = proposed;
            name.SelectAll();
        }
        var types = doc.Types(parent);
        var kind = new ComboBox { HorizontalAlignment = HorizontalAlignment.Stretch, SelectedIndex = 0,
            ItemsSource = types.Select(t => Ui.Text(t switch
            {
                NodeType.String => "Строка", NodeType.Number => "Число", NodeType.Boolean => "Логическое значение",
                NodeType.Object => doc.Flat ? "Секция INI" : "Объект", NodeType.Array => "Массив", _ => "null"
            })).ToArray() };
        kind.SelectedIndex = 0;
        var text = new TextBox { IsUndoEnabled = false, Watermark = Ui.Text("Значение") };
        var flag = new ComboBox { ItemsSource = new[] { "false", "true" }, SelectedIndex = 0,
            HorizontalAlignment = HorizontalAlignment.Stretch };
        var fields = new StackPanel { Spacing = 12, Children = { Label(doc.Paths[parent]) } };
        if (named) fields.Children.Add(Labeled(Ui.Text("Имя поля"), name));
        if (!clone)
        {
            fields.Children.Add(Labeled(Ui.Text("Тип значения"), kind));
            var scalar = Labeled(Ui.Text("Значение"), text);
            var boolean = Labeled(Ui.Text("Значение"), flag);
            fields.Children.Add(scalar);
            fields.Children.Add(boolean);
            void Update()
            {
                if (kind.SelectedIndex < 0) return;
                var type = types[kind.SelectedIndex];
                scalar.IsVisible = type is NodeType.String or NodeType.Number;
                boolean.IsVisible = type == NodeType.Boolean;
                text.Text = type == NodeType.Number ? "0" : "";
            }
            kind.SelectionChanged += (_, _) => Update();
            Update();
        }
        NodeEdit? result = null;
        bool saved = await ProjectDialog(NodeLabel(command), fields, named ? name : kind, () =>
        {
            var type = types[kind.SelectedIndex];
            var edit = new NodeEdit(command, name.Text ?? "", type,
                type == NodeType.Boolean ? (string)flag.SelectedItem! : text.Text ?? "");
            doc.ValidateNode(parent, edit);
            result = edit;
        }, submitLabel: Ui.Text(clone ? "Создать копию" : "Создать"));
        text.Text = "";
        return saved ? result : null;
    }
}
