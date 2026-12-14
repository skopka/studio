using System.Text;
using System.Text.Json;

namespace Skopka.Studio;

internal enum DropAt { Before, Inside, After }

internal sealed partial class Configuration
{
    internal JsonItem? Parent(JsonItem item) => parents.GetValueOrDefault(item);
    internal List<JsonItem> Chain(JsonItem item)
    {
        var route = new List<JsonItem>();
        for (JsonItem? n = item; n != null; n = Parent(n)) route.Add(n);
        route.Reverse();
        return route;
    }

    internal JsonItem? AtOffset(int position)
    {
        var n = Root;
        if (position < n.Start || position > n.End) return null;
        while (true)
        {
            var next = n.Children.LastOrDefault(c => Math.Min(c.KeyStart, c.Start) <= position && position <= c.End);
            if (next == null) return n;
            n = next;
        }
    }

    internal static InvalidDataException BadMove() => new(Ui.Text("Нельзя переместить узел сюда. Проверьте тип, вложенность и имена полей."));

    internal JsonItem Destination(JsonItem source, JsonItem target, DropAt side)
    {
        var from = Parent(source) ?? throw BadMove();
        var to = side == DropAt.Inside ? target : Parent(target);
        if (to == null || source == target || to.Shape != from.Shape || Chain(to).Contains(source) ||
            to.Shape == '{' && to.Children.Any(n => n != source && n.Name == source.Name) ||
            Flat && source.Shape != 0 && to != Root) throw BadMove();
        return to;
    }

    internal (Configuration Result, string Path, HashSet<string> Open) ChangeNode(
        JsonItem item, string? name, JsonItem? target, DropAt side, HashSet<string> open)
    {
        if (Sealed) throw BadMove();
        var from = Parent(item) ?? throw BadMove();
        var to = from;
        var sourceList = from.Children.ToList();
        var destList = sourceList;
        string text;
        if (name != null)
        {
            if (from.Shape != '{' || string.IsNullOrWhiteSpace(name) || name.IndexOfAny(['\r','\n','\0']) >= 0 ||
                Flat && name.IndexOfAny(['=','#',';','[',']']) >= 0 ||
                from.Children.Any(c => c != item && c.Name == name))
                throw new InvalidDataException(Ui.Text("Введите уникальное имя поля."));
            var key = Flat ? name : JsonSerializer.Serialize(name, JsonSerializerOptions.Web);
            text = Text[..item.KeyStart] + key + Text[item.KeyEnd..];
        }
        else
        {
            if (target == null) throw BadMove();
            to = Destination(item, target, side);
            sourceList.Remove(item);
            if (from != to) destList = to.Children.ToList();
            int index = side == DropAt.Inside ? destList.Count : destList.IndexOf(target) + (side == DropAt.After ? 1 : 0);
            destList.Insert(index, item);
            if (from == to && sourceList.SequenceEqual(from.Children)) return (this, Paths[item], open);
            text = Flat || Format == "YAML" ? MoveLines(item, to, destList, index)
                : MoveJson(from, to, sourceList, destList);
        }

        // Reparse and compare every node before replacing the editor buffer, including array reindexing.
        var result = new Configuration(text, syntax: Format);
        if (result.Sealed) throw BadMove();
        if (Format == "JSON5" && !Paths.Keys.SelectMany(n => n.Comments).Order(StringComparer.Ordinal)
                .SequenceEqual(result.Paths.Keys.SelectMany(n => n.Comments).Order(StringComparer.Ordinal)))
            throw BadMove();
        var mapped = new HashSet<string>();
        string? path = null;
        void Verify(JsonItem old, JsonItem next)
        {
            var children = old == from ? sourceList : old == to ? destList : old.Children;
            if (children.Count != next.Children.Count || old.Shape != next.Shape) throw BadMove();
            if (old == item) path = result.Paths[next];
            if (old.Shape == 0)
            {
                if (Format == "YAML" ? scalars[old] != result.scalars[next] || plainYaml.Contains(old) != result.plainYaml.Contains(next)
                    : Raw(old) != result.Raw(next)) throw BadMove();
                if (open.Contains(Paths[old])) mapped.Add(result.Paths[next]);
            }
            for (int i = 0; i < children.Count; i++)
            {
                var child = children[i];
                if (old.Shape == '{' && next.Children[i].Name != (child == item ? name ?? item.Name : child.Name)) throw BadMove();
                Verify(child, next.Children[i]);
            }
        }
        Verify(Root, result.Root);
        return (result, path ?? throw BadMove(), mapped);
    }

    private string MoveJson(JsonItem from, JsonItem to, List<JsonItem> source, List<JsonItem> dest, JsonItem? added = null, string? literal = null)
    {
        var changed = Chain(from).Concat(Chain(to)).ToHashSet();
        string nl = Text.Contains("\r\n") ? "\r\n" : "\n";
        var output = new StringBuilder(Text[..Root.Start]);
        void Write(JsonItem node, int depth)
        {
            if (!changed.Contains(node)) { output.Append(Raw(node)); return; }
            if (node != from && node != to)
            {
                int offset = node.Start;
                foreach (var child in node.Children.Where(changed.Contains))
                {
                    output.Append(Text, offset, child.Start - offset);
                    Write(child, depth + 1);
                    offset = child.End;
                }
                output.Append(Text, offset, node.End - offset);
                return;
            }
            var children = node == from ? source : dest;
            output.Append(node.Shape);
            string indent = new(' ', (depth + 1) * 2);
            for (int i = 0; i < children.Count; i++)
            {
                var child = children[i];
                output.Append(nl).Append(indent);
                foreach (var comment in child.Comments.Take(child.Comments.Count - child.InlineComments))
                    output.Append(comment).Append(nl).Append(indent);
                if (node.Shape == '{')
                {
                    if (child == added) output.Append(JsonSerializer.Serialize(child.Name, Pretty));
                    else output.Append(Text, child.KeyStart, child.KeyEnd - child.KeyStart);
                    output.Append(": ");
                }
                if (child == added) output.Append(literal);
                else Write(child, depth + 1);
                if (i < children.Count - 1) output.Append(',');
                foreach (var comment in child.Comments.TakeLast(child.InlineComments)) output.Append(' ').Append(comment);
            }
            if (children.Count != 0) output.Append(nl).Append(' ', depth * 2);
            output.Append(node.Shape == '{' ? '}' : ']');
        }
        Write(Root, 0);
        return output.Append(Text[Root.End..]).ToString();
    }

    private string MoveLines(JsonItem item, JsonItem to, List<JsonItem> children, int index)
    {
        int Start(JsonItem node)
        {
            int p = Math.Min(node.KeyStart, node.Start);
            int start = p == 0 ? 0 : Text.LastIndexOf('\n', p - 1) + 1;
            while (start > 0)
            {
                int prev = start < 2 ? 0 : Text.LastIndexOf('\n', start - 2) + 1;
                var line = Text[prev..start].TrimStart();
                if (!line.StartsWith('#') && !(Format == "INI" && line.StartsWith(';'))) break;
                start = prev;
            }
            return start;
        }
        int End(JsonItem node)
        {
            if (node.Children.Count > 0) return End(node.Children[^1]);
            var p = Text.IndexOf('\n', node.End);
            return p < 0 ? Text.Length : p + 1;
        }
        int Indent(int start) => Text.AsSpan(start).Length - Text.AsSpan(start).TrimStart(' ').Length;
        var sibling = index + 1 < children.Count ? children[index + 1] : index > 0 ? children[index - 1] : null;
        int insert = sibling == null ? End(to) : index + 1 < children.Count ? Start(sibling) : End(sibling);
        int start = Start(item), end = End(item);
        if (insert > start && insert < end) throw BadMove();
        var nl = Text.Contains("\r\n") ? "\r\n" : "\n";
        var block = Text[start..end];
        if (!Flat && sibling != null)
        {
            int delta = Indent(Start(sibling)) - Indent(start);
            if (delta != 0)
                block = string.Join(nl, block.ReplaceLineEndings("\n").Split('\n').Select(l =>
                    l.Length == 0 ? l : delta > 0 ? new string(' ', delta) + l :
                    l.StartsWith(new string(' ', -delta)) ? l[-delta..] : throw BadMove()));
        }
        if (!block.EndsWith('\n')) block += nl;
        var parent = Parent(item)!;
        string replacement = !Flat && parent != to && parent.Children.Count == 1
            ? new string(' ', Indent(start)) + (parent.Shape == '[' ? "[]" : "{}") + nl : "";
        var rest = Text.Remove(start, end - start).Insert(start, replacement);
        if (insert >= end) insert -= end - start - replacement.Length;
        if (insert > 0 && rest[insert - 1] != '\n') block = nl + block;
        return rest.Insert(insert, block);
    }
}

internal sealed partial class SecretManager
{
    internal async Task<(string Text, string Path, HashSet<string> Open)> ChangeConfigurationNode(
        Configuration doc, Guid key, JsonItem item, string? name, JsonItem? target, DropAt side, HashSet<string> open,
        NodeEdit? action = null)
    {
        if (!doc.Sealed)
        {
            var change = action == null ? doc.ChangeNode(item, name, target, side, open) : doc.EditChildren(item, action, open);
            return (change.Result.Text, change.Path, change.Open);
        }
        doc.RequireSops();
        doc.RequireSingleRecipient(await Recipient(key));
        var plain = new Configuration(await ReadConfiguration(doc, key), syntax: doc.Format);
        JsonItem Find(JsonItem n) => plain.Root.Route(doc.Paths[n])?.Last() ?? throw Configuration.Ambiguous();
        var edit = action == null ? plain.ChangeNode(Find(item), name, target == null ? null : Find(target), side, open)
            : plain.EditChildren(Find(item), action, open);
        var encrypted = await ProtectConfiguration(edit.Result, key, edit.Open);
        return (encrypted, edit.Path, edit.Open);
    }
}
