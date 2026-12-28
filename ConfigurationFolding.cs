using System.Globalization;
using Avalonia;
using Avalonia.Media;
using Avalonia.Media.TextFormatting;

namespace Skopka.Studio;

// Half-open offsets into the original source. Line is zero-based.
internal readonly record struct SourceFold(int Line, int Start, int End, bool Scalar = false);

internal readonly record struct SourcePreview(int Start, int End, string Text);

// While one ciphertext is editable, all other runs still refer to the verified
// source. Only offsets after the editable range can move, even mid-keystroke.
internal sealed class SourceValueEdit(Configuration original, JsonItem target, Dictionary<JsonItem, string> values)
{
    private readonly SourcePreview[] others = original.SourcePreviews(values).Where(p => p.Start != target.Start).ToArray();
    private readonly Dictionary<int, JsonItem> previous = values.Keys.ToDictionary(n => n.Start);
    private readonly bool quoted = target.End > target.Start + 1 && original.Text[target.Start] is '"' or '\'' or '\u0060'
        && original.Text[target.End - 1] == original.Text[target.Start];
    internal string Original => original.Text;
    internal int Start => target.Start + (quoted ? 1 : 0);
    internal int End(int length) => target.End - (quoted ? 1 : 0) + length - Original.Length;

    internal bool Accepts(string text) => End(text.Length) >= Start &&
        text.AsSpan(0, Start).SequenceEqual(Original.AsSpan(0, Start)) &&
        text.AsSpan(End(text.Length)).SequenceEqual(Original.AsSpan(End(Original.Length)));

    internal SourcePreview[] Previews(int length)
    {
        int delta = length - Original.Length;
        return delta == 0 ? others : others.Select(p => p.Start < target.Start ? p :
            p with { Start = p.Start + delta, End = p.End + delta }).ToArray();
    }

    internal Dictionary<JsonItem, string> Rebind(Configuration parsed)
    {
        var result = new Dictionary<JsonItem, string>();
        foreach (var node in parsed.Leaves(parsed.Root).Where(parsed.Encrypted))
        {
            int offset = node.Start > target.Start ? node.Start - (parsed.Text.Length - Original.Length) : node.Start;
            if (previous.TryGetValue(offset, out var old) && original.Paths[old] == parsed.Paths[node] &&
                Original.AsSpan(old.Start, old.End - old.Start).SequenceEqual(parsed.Text.AsSpan(node.Start, node.End - node.Start)))
                result[node] = values[old];
        }
        return result;
    }
}

internal sealed partial class Configuration
{
    internal SourcePreview[] SourcePreviews(Dictionary<JsonItem, string> values)
    {
        return values.Select(pair =>
        {
            var (node, value) = pair;
            // Keep each preview inside its original scalar. In particular, do not let
            // a newline in a secret look like another key in the document.
            if (FieldType(node) == NodeType.String)
            {
                var escaped = System.Text.Json.JsonEncodedText.Encode(value,
                    System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping).ToString();
                value = Flat && escaped.Length > 0 ? escaped : "\"" + escaped + "\"";
            }
            return new SourcePreview(node.Start, node.End, value);
        }).ToArray();
    }

    internal SourceFold[] FoldRanges(bool wrapValues = false)
    {
        if (Flat && !wrapValues) return [];
        var starts = SourceLines(Text);
        var folds = new Dictionary<int, SourceFold>();
        int Line(int offset)
        {
            int i = starts.BinarySearch(offset);
            return i < 0 ? ~i - 1 : i;
        }
        void Visit(JsonItem node)
        {
            int start = node.Start, end = Math.Min(Text.Length, node.End);
            if (node.Shape == 0)
            {
                if (!wrapValues) return;
                while (end > start && Text[end - 1] is '\r' or '\n') end--;
                if (end - start > 1 && Text[start] is '"' or '\'' && Text[end - 1] == Text[start])
                {
                    start++;
                    end--;
                }
                if (end - start <= 3) return;
                int line = Line(start);
                if (!folds.TryGetValue(line, out var previous) || previous.Scalar && end - start > previous.End - previous.Start)
                    folds[line] = new SourceFold(line, start, end, true);
                return;
            }
            if (Flat) { foreach (var child in node.Children) Visit(child); return; }
            if (start >= end) return;
            if (Text[start] == node.Shape && Text[end - 1] == (node.Shape == '{' ? '}' : ']'))
            {
                start++;
                end--;
            }
            else
            {
                // YAML block events end at the next sibling. Keep its indentation
                // and the line break outside the collapsed range.
                if (node == Root) { foreach (var child in node.Children) Visit(child); return; }
                int line = Line(node.KeyStart);
                if (line + 1 >= starts.Count) return;
                start = starts[line + 1];
                while (start > 0 && Text[start - 1] is '\r' or '\n') start--;
                while (end > start && char.IsWhiteSpace(Text[end - 1])) end--;
            }
            int header = Line(start);
            if (end > start && Line(end) > header)
                folds.TryAdd(header, new SourceFold(header, start, end));
            foreach (var child in node.Children) Visit(child);
        }
        Visit(Root);
        if (metadata != null) Visit(metadata);
        return folds.Values.OrderBy(f => f.Start).ToArray();
    }

    internal static List<int> SourceLines(string text)
    {
        List<int> starts = [0];
        for (int i = 0; i < text.Length; i++)
        {
            if (text[i] == '\r' && i + 1 < text.Length && text[i + 1] == '\n') i++;
            if (text[i] is '\r' or '\n') starts.Add(i + 1);
        }
        return starts;
    }
}

// Replace only the drawing run. Selection, clipboard, search, saves and drafts
// continue to use absolute offsets in the original TextBox string.
internal sealed class ConfigurationTextSource : ITextSource
{
    private sealed class Placeholder(int length, FormattedText marker, TextRunProperties properties) : DrawableTextRun
    {
        public override TextRunProperties Properties => properties;
        public override int Length => length;
        public override Size Size => new(marker.WidthIncludingTrailingWhitespace, marker.Height);
        public override double Baseline => marker.Baseline;
        public override void Draw(DrawingContext context, Point origin) => context.DrawText(marker, origin);
    }

    private readonly string text;
    private readonly int[] boundaries;
    private readonly Dictionary<int, TextRunProperties> styles = new();
    private readonly Dictionary<int, (int Length, FormattedText Marker)> hidden = [];

    internal ConfigurationTextSource(string text, TextRunProperties normal, List<SyntaxToken> tokens,
        TextRunProperties[] palette, SourceFold[] folds, IBrush brush, SourcePreview[]? previews, double wrapWidth)
    {
        this.text = text;
        var marker = new FormattedText(" … ", CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
            normal.Typeface, normal.FontRenderingEmSize, brush);
        styles[0] = normal;
        foreach (var token in tokens)
        {
            styles[token.Start] = palette[(int)token.Ink];
            styles[token.Start + token.Length] = normal;
        }
        foreach (var fold in folds)
        {
            hidden[fold.Start] = (fold.End - fold.Start, marker);
            styles[fold.Start] = normal;
        }
        if (previews != null)
        {
            foreach (var preview in previews)
            {
                // A folded string can start just after its opening quote.
                if (hidden.ContainsKey(preview.Start) || hidden.ContainsKey(preview.Start + 1)) continue;
                var label = new FormattedText(preview.Text, CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
                    normal.Typeface, normal.FontRenderingEmSize, brush);
                if (wrapWidth > 0 && double.IsFinite(wrapWidth)) label.MaxTextWidth = wrapWidth;
                label.SetTextDecorations(TextDecorations.Underline);
                hidden[preview.Start] = (preview.End - preview.Start, label);
                styles[preview.Start] = palette[(int)Ink.Encrypted];
                styles.TryAdd(preview.End, normal);
            }
        }
        boundaries = styles.Keys.Order().ToArray();
    }

    public TextRun? GetTextRun(int index)
    {
        if (index >= text.Length) return null;
        if (hidden.TryGetValue(index, out var run)) return new Placeholder(run.Length, run.Marker, styles[index]);
        int i = Array.BinarySearch(boundaries, index);
        if (i < 0) i = ~i - 1;
        int end = i + 1 < boundaries.Length ? boundaries[i + 1] : text.Length;
        return new TextCharacters(text.AsMemory(index, end - index), styles[boundaries[i]]);
    }
}
