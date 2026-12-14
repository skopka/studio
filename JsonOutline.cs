using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Skopka.Studio;

internal sealed class JsonIssue(string message, int offset) : Exception(message)
{
    internal int Offset => offset;
    internal (int Line, int Column) Position(string text)
    {
        int line = 1, col = 1;
        for (int i = 0; i < offset; i++)
        {
            if (text[i] is '\r' or '\n' or '\u2028' or '\u2029')
            {
                if (text[i] != '\n' || i == 0 || text[i - 1] != '\r') line++;
                col = 1;
            }
            else col++;
        }
        return (line, col);
    }
}

internal sealed class JsonItem(string name, int start)
{
    internal string Name => name;
    internal int Start { get; } = start;
    internal int End;
    internal int KeyStart = start, KeyEnd = start;
    internal int InlineComments;
    internal char Shape;
    internal readonly List<JsonItem> Children = [];
    internal readonly List<string> Comments = [];

    internal List<JsonItem>? Route(string query)
    {
        List<JsonItem> chain = [this];
        foreach (var part in JsonOutline.PathParts(query))
        {
            var next = chain[^1].Children.FirstOrDefault(c => c.Name == part);
            if (next == null) return null;
            chain.Add(next);
        }
        return chain;
    }
}

// Preserve source offsets, comments, duplicate names and numeric spelling. Never evaluate input.
internal sealed class JsonOutline(string text, CancellationToken stop = default)
{
    private int pos, count;
    private char Peek => pos < text.Length ? text[pos] : '\0';
    private static readonly Regex Number = new(@"\G[+-]?(?:Infinity|NaN|0[xX][0-9a-fA-F]+|(?:(?:0|[1-9][0-9]*)(?:\.[0-9]*)?|\.[0-9]+)(?:[eE][+-]?[0-9]+)?)", RegexOptions.CultureInvariant);
    private JsonIssue Error(string message) => new(Ui.Text(message), pos);
    private bool Take(char c)
    {
        if (Peek != c) return false;
        pos++;
        return true;
    }
    private static bool Newline(char c) => c is '\r' or '\n' or '\u2028' or '\u2029';
    private static bool Space(char c) => Newline(c) || c is '\t' or '\v' or '\f' or '\uFEFF' ||
        char.GetUnicodeCategory(c) == UnicodeCategory.SpaceSeparator;

    private void Trivia(JsonItem? previous, List<string> next)
    {
        while (pos < text.Length)
        {
            if (Space(Peek))
            {
                if (Newline(Peek)) previous = null;
                pos++;
                continue;
            }
            if (Peek != '/' || pos + 1 >= text.Length || text[pos + 1] is not ('*' or '/')) break;
            int start = pos;
            pos += 2;
            if (text[start + 1] == '/') { while (pos < text.Length && !Newline(Peek)) pos++; }
            else
            {
                int end = text.IndexOf("*/", pos, StringComparison.Ordinal);
                if (end < 0) throw new JsonIssue(Ui.Text("Незакрытый комментарий"), start);
                pos = end + 2;
            }
            if (previous != null) previous.InlineComments++;
            (previous?.Comments ?? next).Add(text[start..pos]);
        }
    }

    private char Hex(int digits)
    {
        int value = 0;
        for (int i = 0; i < digits; i++)
        {
            if (!Uri.IsHexDigit(Peek)) throw Error("Ожидается шестнадцатеричная цифра");
            value = value * 16 + Uri.FromHex(Peek);
            pos++;
        }
        return (char)value;
    }

    internal string Quoted()
    {
        var quote = text[pos++];
        var result = new StringBuilder();
        while (pos < text.Length)
        {
            if (Take(quote)) return result.ToString();
            if (Peek is '\r' or '\n') break;
            if (!Take('\\')) { result.Append(text[pos++]); continue; }
            if (pos == text.Length) break;
            char c = text[pos++];
            if (Newline(c)) { if (c == '\r') Take('\n'); continue; }
            result.Append(c switch
            {
                'u' => Hex(4), 'x' => Hex(2), 't' => '\t', 'r' => '\r', 'n' => '\n',
                'b' => '\b', 'f' => '\f', 'v' => '\v', '0' when !char.IsAsciiDigit(Peek) => '\0',
                >= '0' and <= '9' => throw new JsonIssue(Ui.Text("Недопустимая escape-последовательность"), pos - 1),
                _ => c
            });
        }
        throw Error("Незакрытая строка");
    }

    private string Property()
    {
        if (Peek is '\'' or '"') return Quoted();
        var key = new StringBuilder();
        while (pos < text.Length)
        {
            int start = pos;
            if (Take('\\'))
            {
                if (!Take('u')) throw Error("Ожидается имя свойства");
                key.Append(Hex(4));
            }
            else
            {
                int width = char.IsSurrogatePair(text, pos) ? 2 : 1;
                key.Append(text, pos, width);
                pos += width;
            }
            int index = key.Length - (pos - start == 2 ? 2 : 1);
            var cat = index + 1 < key.Length ? CharUnicodeInfo.GetUnicodeCategory(text, start) : char.GetUnicodeCategory(key[index]);
            if (key[index] is '$' or '_' || cat is UnicodeCategory.UppercaseLetter or UnicodeCategory.LowercaseLetter
                or UnicodeCategory.TitlecaseLetter or UnicodeCategory.ModifierLetter or UnicodeCategory.OtherLetter or UnicodeCategory.LetterNumber ||
                index > 0 && (key[index] is '\u200C' or '\u200D' || cat is UnicodeCategory.NonSpacingMark or
                    UnicodeCategory.SpacingCombiningMark or UnicodeCategory.DecimalDigitNumber or UnicodeCategory.ConnectorPunctuation))
                continue;
            if (pos - start > 2) throw new JsonIssue(Ui.Text("Ожидается имя свойства"), start);
            pos = start;
            key.Length = index;
            break;
        }
        return key.Length > 0 ? key.ToString() : throw Error("Ожидается имя свойства");
    }

    private JsonItem Value(string name, int depth, List<string> comments)
    {
        stop.ThrowIfCancellationRequested();
        if (depth > 128 || ++count > 100000) throw Error("Превышен лимит дерева");
        var node = new JsonItem(name, pos);
        node.Comments.AddRange(comments);
        comments.Clear();
        if (Peek is '{' or '[')
        {
            node.Shape = text[pos++];
            var close = node.Shape == '{' ? '}' : ']';
            Trivia(null, comments);
            while (!Take(close))
            {
                int keyStart = pos, keyEnd = pos;
                string key = node.Children.Count.ToString(CultureInfo.InvariantCulture);
                if (close == '}')
                {
                    key = Property();
                    keyEnd = pos;
                    Trivia(null, comments);
                    if (!Take(':')) throw Error("Ожидается двоеточие");
                    Trivia(null, comments);
                }
                var item = Value(key, depth + 1, comments);
                item.KeyStart = keyStart;
                item.KeyEnd = keyEnd;
                node.Children.Add(item);
                Trivia(item, comments);
                if (Take(close)) break;
                if (!Take(',')) throw Error("Ожидается запятая или закрывающая скобка");
                Trivia(item, comments);
            }
            node.Comments.AddRange(comments);
            comments.Clear();
        }
        else if (Peek is '\'' or '"') Quoted();
        else if (text.AsSpan(pos).StartsWith("true") || text.AsSpan(pos).StartsWith("null")) pos += 4;
        else if (text.AsSpan(pos).StartsWith("false")) pos += 5;
        else
        {
            var match = Number.Match(text, pos);
            if (!match.Success) throw Error("Ожидается значение");
            pos += match.Length;
        }
        node.End = pos;
        return node;
    }

    internal JsonItem Parse()
    {
        List<string> comments = [];
        Trivia(null, comments);
        var root = Value("$", 0, comments);
        Trivia(root, comments);
        root.Comments.AddRange(comments);
        if (pos != text.Length) throw Error("Лишний текст после значения");
        return root;
    }

    internal static IEnumerable<string> PathParts(string path)
    {
        path = path.Trim();
        var reader = new JsonOutline(path);
        if (reader.Peek == '$' && (path.Length == 1 || path[1] is '.' or '[')) reader.pos++;
        while (reader.pos < path.Length)
        {
            bool bracket = reader.Take('[');
            if (!bracket && reader.pos != 0 && !reader.Take('.')) throw new FormatException();
            if (bracket && reader.Peek is '\'' or '"') yield return reader.Quoted();
            else
            {
                int start = reader.pos;
                while (reader.pos < path.Length && reader.Peek is not ('.' or '[' or ']')) reader.pos++;
                if (start == reader.pos) throw new FormatException();
                yield return path[start..reader.pos];
            }
            if (bracket && !reader.Take(']')) throw new FormatException();
        }
    }
}
