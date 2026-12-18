using System.Globalization;
using Avalonia;
using Avalonia.Media;
using Avalonia.Media.TextFormatting;

namespace Skopka.Studio;

// Half-open offsets into the original source. Line is zero-based.
internal readonly record struct SourceFold(int Line, int Start, int End, bool Scalar = false);

internal sealed partial class Configuration
{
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
    private readonly Dictionary<int, int> hidden = [];
    private readonly FormattedText marker;

    internal ConfigurationTextSource(string text, TextRunProperties normal, List<SyntaxToken> tokens,
        TextRunProperties[] palette, SourceFold[] folds, IBrush brush)
    {
        this.text = text;
        marker = new FormattedText(" … ", CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
            normal.Typeface, normal.FontRenderingEmSize, brush);
        styles[0] = normal;
        foreach (var token in tokens)
        {
            styles[token.Start] = palette[(int)token.Ink];
            styles[token.Start + token.Length] = normal;
        }
        foreach (var fold in folds)
        {
            hidden[fold.Start] = fold.End - fold.Start;
            styles[fold.Start] = normal;
        }
        boundaries = styles.Keys.Order().ToArray();
    }

    public TextRun? GetTextRun(int index)
    {
        if (index >= text.Length) return null;
        if (hidden.TryGetValue(index, out var length)) return new Placeholder(length, marker, styles[index]);
        int i = Array.BinarySearch(boundaries, index);
        if (i < 0) i = ~i - 1;
        int end = i + 1 < boundaries.Length ? boundaries[i + 1] : text.Length;
        return new TextCharacters(text.AsMemory(index, end - index), styles[boundaries[i]]);
    }
}
