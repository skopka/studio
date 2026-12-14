using System.Globalization;
using System.Text;

namespace Skopka.Studio;

internal enum JsonLayout { Original, Compact, Formatted }

internal static class JsonPresentation
{
    // Format only validated input. Keep the original literals, ordering, comments and duplicate keys.
    public static string Render(string source, JsonLayout layout, bool unicode)
    {
        bool preserve = layout == JsonLayout.Original;
        bool pretty = layout == JsonLayout.Formatted;
        if (preserve && !unicode) return source;
        var output = new StringBuilder(source.Length);
        int depth = 0;
        bool breakBefore = false, sourceBreak = false;
        char previous = '\0';
        void Line()
        {
            if (output.Length == 0) return;
            if (output[^1] != '\n') output.Append('\n');
            if (pretty) output.Append(' ', depth * 2);
        }
        for (int i = 0; i < source.Length;)
        {
            if (output.Length > 2_000_000) throw new JsonIssue(Ui.Text("Превышен лимит дерева"), 0);
            char c = source[i];
            if (char.IsWhiteSpace(c) || c == '\uFEFF')
            {
                if (preserve) output.Append(c);
                if (c is '\r' or '\n' or '\u2028' or '\u2029') sourceBreak = true;
                i++;
                continue;
            }
            if (c == '/')
            {
                bool single = source[i + 1] == '/';
                int end = single ? source.AsSpan(i).IndexOfAny("\r\n\u2028\u2029") : source.IndexOf("*/", i + 2, StringComparison.Ordinal) + 2;
                if (single) end = end < 0 ? source.Length : i + end;
                if (!preserve)
                {
                    if (sourceBreak || previous is '{' or '[' && pretty) Line();
                    else if (pretty && output.Length > 0) output.Append(' ');
                }
                output.Append(source, i, end - i);
                i = end;
                breakBefore |= single || sourceBreak;
                previous = '/';
                sourceBreak = false;
                continue;
            }
            bool closing = c is ']' or '}';
            if (closing) depth--;
            if (!preserve)
            {
                if (breakBefore || pretty && closing && previous is not ('[' or '{')) Line();
                else if (pretty && previous is ':' or '/') output.Append(' ');
            }
            sourceBreak = breakBefore = false;
            previous = c;
            if (c is '[' or '{')
            {
                depth++;
                var rest = source.AsSpan(i + 1).TrimStart();
                breakBefore = pretty && !rest.IsEmpty && rest[0] is not (']' or '}');
            }
            if (c == ',') breakBefore = pretty;
            if (c is '"' or '\'')
            {
                output.Append(c);
                i++;
                while (i < source.Length && source[i] != c)
                {
                    if (source[i] == '\\') Escape(source, ref i, c, unicode, output);
                    else output.Append(source[i++]);
                }
            }
            else if (c == '\\')
            {
                Escape(source, ref i, '\0', unicode, output);
                continue;
            }
            output.Append(source[i++]);
        }
        return output.ToString();
    }

    private static void Escape(string source, ref int index, char quote, bool unicode, StringBuilder output)
    {
        static char Code(string s, int start) => (char)int.Parse(s.AsSpan(start + 2, 4), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
        if (!unicode || source[index + 1] != 'u')
        {
            output.Append(source, index, 2);
            index += 2;
            return;
        }
        char value = Code(source, index);
        if (char.IsHighSurrogate(value) && index + 12 <= source.Length && source.AsSpan(index + 6).StartsWith("\\u")
            && char.IsLowSurrogate(Code(source, index + 6)))
        {
            output.Append(value).Append(Code(source, index + 6));
            index += 12;
            return;
        }
        bool followsZeroEscape = index >= 2 && source[index - 2] == '\\' && source[index - 1] == '0' && char.IsAsciiDigit(value);
        if (followsZeroEscape || value == quote || value is '\\' or '\u2028' or '\u2029' || char.IsControl(value) || char.IsSurrogate(value))
            output.Append(source, index, 6);
        else output.Append(value);
        index += 6;
    }
}
