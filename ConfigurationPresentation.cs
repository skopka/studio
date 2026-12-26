using System.Text;
using System.Text.Json;
using YamlDotNet.Core;
using YamlDotNet.Core.Events;

namespace Skopka.Studio;

internal enum SourceAction { Format, Compact, DecodeUnicode }

internal sealed partial class Configuration
{
    internal bool Supports(SourceAction action) => !Flat || action == SourceAction.Format;

    // Work on the actual source, including metadata omitted from the editor tree.
    // No access to the vault or the SOPS process is required here.
    internal string Transform(SourceAction action)
    {
        if (!Supports(action)) throw new InvalidOperationException();
        try
        {
            string result = Format switch
            {
                "INI" or ".env" => FormatAssignments(),
                "YAML" => TransformYaml(action),
                _ => JsonPresentation.Render(Text, action switch
                {
                    SourceAction.Compact => JsonLayout.Compact,
                    SourceAction.Format => JsonLayout.Formatted,
                    _ => JsonLayout.Original
                }, action == SourceAction.DecodeUnicode)
            };
            if (result == Text) return Text;
            var parsed = new Configuration(result, syntax: Format);
            if (parsed.Format != Format || parsed.Sealed != Sealed) throw UnsafeFormat();
            if (Sealed && Format == "JSON")
            {
                // Compare ordered tokens, including duplicate properties and the entire SOPS envelope.
                using var a = JsonDocument.Parse(Text, new JsonDocumentOptions { MaxDepth = 129 });
                using var b = JsonDocument.Parse(result, new JsonDocumentOptions { MaxDepth = 129 });
                if (!SameJson(a.RootElement, b.RootElement)) throw UnsafeFormat();
            }
            return result;
        }
        catch (Exception ex) when (ex is JsonIssue or YamlException or JsonException or ArgumentException)
        {
            throw UnsafeFormat();
        }
    }

    private static InvalidDataException UnsafeFormat() =>
        new(Ui.Text("Не удалось сохранить структуру, значения или комментарии. Текст не изменён."));

    private static bool SameJson(JsonElement a, JsonElement b)
    {
        if (a.ValueKind != b.ValueKind) return false;
        switch (a.ValueKind)
        {
            case JsonValueKind.Object:
                var properties = b.EnumerateObject();
                foreach (var p in a.EnumerateObject())
                    if (!properties.MoveNext() || !properties.Current.NameEquals(p.Name) ||
                        !SameJson(p.Value, properties.Current.Value)) return false;
                return !properties.MoveNext();
            case JsonValueKind.Array:
                var items = b.EnumerateArray();
                foreach (var item in a.EnumerateArray())
                    if (!items.MoveNext() || !SameJson(item, items.Current)) return false;
                return !items.MoveNext();
            case JsonValueKind.String: return a.ValueEquals(b.GetString());
            default: return a.GetRawText() == b.GetRawText();
        }
    }

    private string FormatAssignments()
    {
        // Only replace the separator. Never split the file at newlines inside quoted values,
        // rewrite comments, or touch sops_* / [sops] metadata hidden from Root.
        var output = new StringBuilder(Text.Length);
        int start = 0;
        foreach (var item in Leaves(Root))
        {
            output.Append(Text, start, item.KeyEnd - start);
            if (Format == "INI") output.Append(" = ");
            else
            {
                output.Append('=');
                // Everything after '=' is significant to the SOPS dotenv reader.
                if (Sealed)
                {
                    start = Text.IndexOf('=', item.KeyEnd) + 1;
                    continue;
                }
                if (item.Start == item.End && item.Start < Text.Length && Text[item.Start] == '#') output.Append(' ');
            }
            start = item.Start;
        }
        return output.Append(Text, start, Text.Length - start).ToString();
    }

    private List<ParsingEvent> YamlEvents(string source)
    {
        // YamlDotNet 18 can reject a comment after a flow collection when the
        // parser consumes comment tokens. Merge them by source offset instead.
        var parser = new Parser(new StringReader(source));
        var events = new List<ParsingEvent>();
        using var comments = Comments().GetEnumerator();
        bool more = comments.MoveNext();
        while (parser.MoveNext())
        {
            var current = parser.Current!;
            if (current is not (StreamStart or DocumentStart))
                while (more && comments.Current.Start.Index <= current.Start.Index)
                {
                    Add(comments.Current);
                    more = comments.MoveNext();
                }
            Add(current);
        }
        if (more) throw UnsafeFormat();
        return events;

        IEnumerable<Comment> Comments()
        {
            if (!source.Contains('#')) yield break;
            var scanner = new Scanner(new StringReader(source), skipComments: false);
            while (scanner.MoveNext())
                if (scanner.Current is YamlDotNet.Core.Tokens.Comment c)
                    yield return new Comment(c.Value, c.IsInline, c.Start, c.End);
        }

        void Add(ParsingEvent e)
        {
            if (events.Count >= 200_000) throw UnsafeFormat();
            // YamlDotNet marks comments after a flow comma as standalone even
            // when they share the line with the preceding scalar.
            if (e is Comment { IsInline: false } c && events.Count > 0 && events[^1] is Scalar last &&
                last.End.Line == c.Start.Line && last.End.Index <= c.Start.Index &&
                source.AsSpan((int)last.End.Index, (int)(c.Start.Index - last.End.Index)).Trim().SequenceEqual(","))
                e = new Comment(c.Value, true, c.Start, c.End);
            // A comment after a flow closing bracket follows the last child in block style.
            // Keep stricter event positions in SOPS, where comments can be authenticated.
            if (!Sealed && e is Comment && events.Count > 0 && events[^1] is SequenceEnd or MappingEnd)
            {
                int at = events.Count;
                while (at > 0 && events[at - 1] is SequenceEnd or MappingEnd) at--;
                events.Insert(at, e);
            }
            else events.Add(e);
        }
    }

    private string TransformYaml(SourceAction action)
    {
        var events = YamlEvents(Text);
        string result;
        if (action == SourceAction.DecodeUnicode)
        {
            var output = new StringBuilder(Text.Length);
            int start = 0;
            foreach (var scalar in events.OfType<Scalar>())
            {
                if (scalar.Style != ScalarStyle.DoubleQuoted) continue;
                int from = (int)scalar.Start.Index, to = (int)scalar.End.Index;
                if (Text[from] != '"') continue;
                output.Append(Text, start, from - start);
                output.Append(JsonPresentation.Render(Text[from..to], JsonLayout.Original, true));
                start = to;
            }
            result = output.Append(Text, start, Text.Length - start).ToString();
        }
        else
        {
            bool compact = action == SourceAction.Compact;
            var newline = Text.Contains("\r\n") ? "\r\n" : "\n";
            using var writer = new StringWriter();
            var emitter = new Emitter(writer, new EmitterSettings().WithIndentedSequences()
                .WithBestWidth(int.MaxValue).WithNewLine(newline));
            foreach (var e in events)
            {
                if (compact && e is Comment) continue; // Flow emission drops comments. Reinsert below.
                emitter.Emit(e switch
                {
                    MappingStart m => new MappingStart(m.Anchor, m.Tag, m.IsImplicit,
                        compact ? MappingStyle.Flow : MappingStyle.Block),
                    SequenceStart s => new SequenceStart(s.Anchor, s.Tag, s.IsImplicit,
                        compact ? SequenceStyle.Flow : SequenceStyle.Block),
                    Scalar { Style: ScalarStyle.Plain, Value: "" } s when s.Tag.IsEmpty =>
                        new Scalar(s.Anchor, s.Tag, "null", ScalarStyle.Plain, true, false),
                    _ => e
                });
                if (writer.GetStringBuilder().Length > 2_000_000) throw UnsafeFormat();
            }
            result = PreserveYamlTokens(events, writer.ToString(), compact, newline);
        }
        var check = YamlEvents(result);
        if (events.Count != check.Count) throw UnsafeFormat();
        for (int i = 0; i < events.Count; i++)
        {
            var original = events[i];
            var next = check[i];
            if (original.GetType() != next.GetType() ||
                original is NodeEvent node && (node.Tag != ((NodeEvent)next).Tag || node.Anchor != ((NodeEvent)next).Anchor) ||
                original is Comment && !Text.AsSpan((int)original.Start.Index, (int)(original.End.Index - original.Start.Index))
                    .SequenceEqual(result.AsSpan((int)next.Start.Index, (int)(next.End.Index - next.Start.Index))) ||
                original is Scalar scalar && !SameYamlScalar(scalar, (Scalar)next)) throw UnsafeFormat();
        }
        return result;
    }

    private static bool SameYamlScalar(Scalar a, Scalar b)
    {
        if (a.Style == ScalarStyle.Plain && a.Value.Length == 0)
            return b.Style == ScalarStyle.Plain && b.Value is "" or "null";
        if (a.Value != b.Value) return false;
        if ((a.Style == ScalarStyle.Plain) == (b.Style == ScalarStyle.Plain)) return true;
        // A flow collection must quote strings containing flow delimiters, e.g. ENC[...].
        return a.Style == ScalarStyle.Plain && a.Value.IndexOfAny(['[', ']', '{', '}', ',']) >= 0;
    }

    private string PreserveYamlTokens(List<ParsingEvent> original, string emitted, bool compact, string newline)
    {
        var tokens = YamlEvents(emitted);
        var output = new StringBuilder(emitted.Length);
        int start = 0, index = 0;
        foreach (var e in original)
        {
            if (index >= tokens.Count) throw UnsafeFormat();
            var token = tokens[index];
            if (e is Comment comment)
            {
                // SOPS recognizes #ENC[...] but not "# ENC[...]". Its MAC can still
                // verify if a serializer introduces that space and breaks decryption.
                int at = (int)token.Start.Index;
                output.Append(emitted, start, at - start);
                if (compact && output.Length > 0 && output[^1] != '\n')
                    output.Append(comment.IsInline ? " " : newline);
                output.Append(Text, (int)e.Start.Index, (int)(e.End.Index - e.Start.Index));
                if (compact)
                {
                    output.Append(newline);
                    start = at;
                }
                else
                {
                    if (token is not Comment) throw UnsafeFormat();
                    start = (int)token.End.Index;
                    index++;
                }
                continue;
            }
            if (e.GetType() != token.GetType()) throw UnsafeFormat();
            index++;
            // Reformatting alone must not silently decode \u escapes.
            if (e is not Scalar { Style: ScalarStyle.DoubleQuoted }) continue;
            var literal = Text.AsSpan((int)e.Start.Index, (int)(e.End.Index - e.Start.Index));
            if (literal.ContainsAny('\r', '\n')) continue;
            output.Append(emitted, start, (int)token.Start.Index - start).Append(literal);
            start = (int)token.End.Index;
        }
        return output.Append(emitted, start, emitted.Length - start).ToString();
    }
}
