using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Media;
using Avalonia.Media.TextFormatting;
using Avalonia.Utilities;

namespace Skopka.Studio;

internal enum Ink { Key, String, Number, Literal, Comment, Encrypted }

internal readonly record struct SyntaxToken(int Start, int Length, Ink Ink);

internal static class ConfigurationSyntax
{
    // Keep source offsets even when the document is incomplete or invalid.
    internal static List<SyntaxToken> Scan(string text, string? format)
    {
        List<SyntaxToken> result = [];
        bool flat = format is ".env" or "INI", ini = format == "INI";
        bool yaml = format == "YAML";
        bool block = false;
        int scalarIndent = -1;
        for (int line = 0; line < text.Length;)
        {
            int end = text.IndexOf('\n', line);
            if (end < 0) end = text.Length;
            int i = line;
            line = end + 1;
            if (end > i && text[end-1] == '\r') end--;
            int start = i;
            SkipSpace();
            int indent = i - start;
            if (i == end) continue;
            if (scalarIndent >= 0 && indent > scalarIndent) { Add(i, end, Ink.String); continue; }
            scalarIndent = -1;
            if (flat)
            {
                if (Comment(i)) { Add(i, end, Ink.Comment); continue; }
                if (ini && text[i] == '[')
                {
                    int close = text.IndexOf(']', i, end-i);
                    Add(i, close < 0 ? end : close+1, Ink.Key);
                    if (close >= 0 && close+1 < end) Add(close+1, end, Ink.Comment);
                    continue;
                }
                if (!ini && (At(i, "export ") || At(i, "export\t"))) { Add(i, i+6, Ink.Literal); i += 7; SkipSpace(); }
                int eq = text.IndexOf('=', i, end-i);
                if (eq < 0) continue;
                Add(i, eq, Ink.Key);
                i = eq+1;
                SkipSpace();
                int value = i;
                while (i < end && !Comment(i))
                {
                    if (text[i] is '"' or '\'' || ini && text[i] == '`') Quoted();
                    else i++;
                }
                Add(value, i, Scalar(value, i));
                Add(i, end, Ink.Comment);
                continue;
            }
            while (i < end)
            {
                int from = i;
                if (block || !yaml && At(i, "/*"))
                {
                    if (!block) i += 2;
                    int close = text.IndexOf("*/", i, end-i, StringComparison.Ordinal);
                    block = close < 0;
                    i = block ? end : close+2;
                    Add(from, i, Ink.Comment);
                    continue;
                }
                if (yaml ? Comment(i) : At(i, "//")) { Add(i, end, Ink.Comment); break; }
                if (char.IsWhiteSpace(text[i]) || "{}[],:".Contains(text[i]) ||
                    yaml && text[i] == '-' && (i+1 == end || char.IsWhiteSpace(text[i+1]))) { i++; continue; }
                if (yaml && text[i] is '|' or '>') { scalarIndent = indent; Add(i, end, Ink.Literal); break; }
                if (text[i] is '"' or '\'') Quoted();
                else if (At(i,"ENC[")) { while (i < end && text[i++] != ']') { } }
                else
                {
                    while (i < end && !"{}[],".Contains(text[i]) &&
                        !(text[i] == ':' && (!yaml || i+1 == end || char.IsWhiteSpace(text[i+1]))) &&
                        !(yaml ? Comment(i) : char.IsWhiteSpace(text[i]) || At(i,"//") || At(i,"/*"))) i++;
                }
                int to = i;
                SkipSpace();
                Add(from, to, i < end && text[i] == ':' ? Ink.Key : Scalar(from, to));
            }

            bool At(int pos, string token) => text.AsSpan(pos, end-pos).StartsWith(token, StringComparison.Ordinal);
            bool Comment(int pos) => (text[pos] == '#' || ini && text[pos] == ';') &&
                (pos == start || char.IsWhiteSpace(text[pos-1]) || flat);
            void SkipSpace() { while (i < end && char.IsWhiteSpace(text[i])) i++; }
            void Quoted()
            {
                char quote = text[i++];
                while (i < end)
                {
                    char c = text[i++];
                    if (c == quote) break;
                    if (c == '\\' && i < end && !(yaml && quote == '\'')) i++;
                }
            }
            Ink Scalar(int a, int b)
            {
                var s = text.AsSpan(a, b-a).Trim();
                if (s.StartsWith("ENC[") || s.StartsWith("\"ENC[") || s.StartsWith("'ENC[")) return Ink.Encrypted;
                if (s is "true" or "false" or "null" or "NaN" or "Infinity" ||
                    yaml && (s is "~" or "True" or "False" or "Null")) return Ink.Literal;
                if (double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out _) ||
                    s.StartsWith("0x") && ulong.TryParse(s[2..], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out _))
                    return Ink.Number;
                return Ink.String;
            }
            void Add(int a, int b, Ink role)
            {
                while (b > a && char.IsWhiteSpace(text[b-1])) b--;
                if (b > a && result.Count <= 30000) result.Add(new(a, b-a, role));
            }
        }
        return result;
    }
}

public sealed class SourcePresenter : TextPresenter
{
    internal static readonly AttachedProperty<string?> SyntaxProperty =
        AvaloniaProperty.RegisterAttached<SourcePresenter, Control, string?>("Syntax", inherits: true);

    internal static readonly AttachedProperty<SourceFold[]?> FoldsProperty =
        AvaloniaProperty.RegisterAttached<SourcePresenter, Control, SourceFold[]?>("Folds", inherits: true);

    public SourcePresenter()
    {
        ActualThemeVariantChanged += (_, _) => InvalidateTextLayout();
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == SyntaxProperty || change.Property == FoldsProperty) InvalidateTextLayout();
    }

    protected override TextLayout CreateTextLayout()
    {
        var layout = base.CreateTextLayout();
        if (Text is not { Length: > 0 and <= 2_000_000 } text || !string.IsNullOrEmpty(PreeditText)) return layout;
        var tokens = ConfigurationSyntax.Scan(text, GetValue(SyntaxProperty));
        var folds = GetValue(FoldsProperty);
        if (tokens.Count is 0 or > 30000)
        {
            if (folds is not { Length: > 0 }) return layout;
            tokens = [];
        }

        var face = new Typeface(FontFamily, FontStyle, FontWeight, FontStretch);
        var styles = Enum.GetValues<Ink>().Select(ink => new GenericTextRunProperties(face, FontSize,
            foregroundBrush: this.FindResource(ActualThemeVariant, "Syntax" + ink) as IBrush ?? Foreground)).ToArray();
        List<ValueSpan<TextRunProperties>> spans = new(tokens.Count);
        int a = Math.Min(SelectionStart, SelectionEnd), b = Math.Max(SelectionStart, SelectionEnd);
        bool selected = a != b && ShowSelectionHighlight && SelectionForegroundBrush != null;
        foreach (var token in tokens)
        {
            int start = token.Start, end = start + token.Length;
            var style = styles[(int)token.Ink];
            if (!selected || start >= b || end <= a) spans.Add(new(start, token.Length, style));
            else
            {
                if (start < a) spans.Add(new(start, a-start, style));
                if (end > b) spans.Add(new(b, end-b, style));
            }
        }
        if (selected)
        {
            int index = spans.FindIndex(s => s.Start >= b);
            spans.Insert(index < 0 ? spans.Count : index,
                new(a, b-a, new GenericTextRunProperties(face, FontSize, foregroundBrush: SelectionForegroundBrush)));
        }
        if (folds is { Length: > 0 } && folds[^1].End <= text.Length)
        {
            var normal = new GenericTextRunProperties(face, FontSize, foregroundBrush: Foreground);
            var source = new FoldedSource(text, normal, spans, folds, this.FindResource("AccentInk") as IBrush ?? Brushes.Teal);
            var paragraph = new GenericTextParagraphProperties(normal, TextAlignment, TextWrapping, LineHeight, LetterSpacing);
            using (layout) return new TextLayout(source, paragraph, TextTrimming.None, layout.MaxWidth, layout.MaxHeight, 0);
        }
        using (layout)
            return new TextLayout(text, face, FontSize, Foreground, TextAlignment, TextWrapping,
                flowDirection: FlowDirection, maxWidth: layout.MaxWidth, maxHeight: layout.MaxHeight,
                lineHeight: LineHeight, letterSpacing: LetterSpacing, textStyleOverrides: spans);
    }
}
