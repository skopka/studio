using System.Buffers;
using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;

namespace Skopka.Studio;

internal static class Base64Text
{
    internal enum Result { Empty, Invalid, Binary, TooLarge, Text }
    internal const int Limit = 1024 * 1024;

    internal static bool LooksEncoded(string input) =>
        Parse(input, out _, probe: true) == Result.Text;

    internal static Result Decode(string input, out string text) => Parse(input, out text, probe: false);

    private static Result Parse(string input, out string text, bool probe)
    {
        text = "";
        if (input.Length > Limit) return Result.TooLarge;
        if (string.IsNullOrWhiteSpace(input)) return Result.Empty;

        // Normalize the standard alphabet for the URL decoder, which also accepts unpadded input.
        bool standard = false, url = false;
        int length = 0, padding = 0;
        var chars = new char[input.Length];
        byte[]? bytes = null;
        try
        {
            foreach (char c in input)
            {
                if (c is ' ' or '\t' or '\r' or '\n') continue;
                if (c == '=') { padding++; continue; }
                if (padding != 0) return Result.Invalid;
                if (c is '+' or '/') standard = true;
                else if (c is '-' or '_') url = true;
                else if (!char.IsAsciiLetterOrDigit(c)) return Result.Invalid;
                chars[length++] = c switch { '+' => '-', '/' => '_', _ => c };
            }
            if (length == 0 || (standard && url) || padding > 2 ||
                (padding != 0 && (length + padding) % 4 != 0)) return Result.Invalid;
            // Avoid suggesting Base64 for short, ambiguous names and identifiers.
            if (probe && length < 6 && padding == 0 && !standard && !url) return Result.Invalid;

            var encoded = chars.AsSpan(0, length);
            if (!Base64Url.IsValid(encoded, out int count)) return Result.Invalid;
            bytes = new byte[count];
            Base64Url.DecodeFromChars(encoded, bytes);

            // Do not materialize a plaintext string just to show a hint.
            ReadOnlySpan<byte> rest = bytes.AsSpan(0, count);
            while (!rest.IsEmpty)
            {
                if (Rune.DecodeFromUtf8(rest, out var rune, out int consumed) != OperationStatus.Done ||
                    (Rune.IsControl(rune) && rune.Value is not ('\t' or '\r' or '\n'))) return Result.Binary;
                rest = rest[consumed..];
            }
            if (!probe) text = Encoding.UTF8.GetString(bytes, 0, count);
            return Result.Text;
        }
        finally
        {
            Array.Clear(chars);
            if (bytes != null) CryptographicOperations.ZeroMemory(bytes);
        }
    }
}
