using System.Buffers.Binary;
using System.Globalization;
using System.Security.Cryptography;

namespace Skopka.Studio;

// RFC 6238, default profile for a manually entered Base32 authenticator key.
internal static class Totp
{
    internal const int Period = 30;
    internal const int MaxInput = 1024;
    private const string Alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZ234567";

    internal static (long Counter, int Seconds, double Sweep) At(DateTimeOffset now)
    {
        const int interval = Period * 1000;
        long counter = Math.DivRem(now.ToUnixTimeMilliseconds(), interval, out long elapsed);
        long remaining = interval - elapsed;
        return (counter, (int)((remaining + 999) / 1000), 360.0 * remaining / interval);
    }

    internal static string Normalize(string input)
    {
        if (input.Length == 0) return "";
        static InvalidDataException Invalid() =>
            new(Ui.Text("Введите корректный ключ OTP в формате Base32 (A–Z, 2–7)."));
        if (input.Length > MaxInput) throw Invalid();
        var compact = new string(input.Where(c => c != '-' && !char.IsWhiteSpace(c)).ToArray()).ToUpperInvariant();
        var key = compact.TrimEnd('=');
        if (key.Length == 0 || key.Length % 8 is 1 or 3 or 6 ||
            (compact.Length != key.Length && compact.Length != (key.Length + 7) / 8 * 8) ||
            key.Any(c => !Alphabet.Contains(c))) throw Invalid();
        // The last group may have unused low bits, which must be zero.
        int unused = key.Length * 5 % 8;
        if ((Alphabet.IndexOf(key[^1]) & ((1 << unused) - 1)) != 0) throw Invalid();
        return key;
    }

    internal static bool ValidFor(SecretKind kind, string? key)
    {
        if (key == "") return true;
        if (kind != SecretKind.Login || key == null) return false;
        try { return Normalize(key) == key; }
        catch (InvalidDataException) { return false; }
    }

    internal static string Code(ReadOnlySpan<char> key, long counter)
    {
        if (key.IsEmpty || key.Length > MaxInput) throw new InvalidDataException();
        Span<byte> bytes = stackalloc byte[key.Length * 5 / 8];
        Span<byte> message = stackalloc byte[8];
        Span<byte> hash = stackalloc byte[HMACSHA1.HashSizeInBytes];
        try
        {
            int buffer = 0, bits = 0, offset = 0;
            foreach (char c in key)
            {
                int digit = Alphabet.IndexOf(c);
                if (digit < 0) throw new InvalidDataException();
                buffer = (buffer << 5) | digit;
                bits += 5;
                if (bits < 8) continue;
                bits -= 8;
                bytes[offset++] = (byte)(buffer >> bits);
            }
            BinaryPrimitives.WriteInt64BigEndian(message, counter);
            HMACSHA1.HashData(bytes, message, hash);
            int binary = BinaryPrimitives.ReadInt32BigEndian(hash[(hash[^1] & 15)..]) & int.MaxValue;
            return (binary % 1_000_000).ToString("D6", CultureInfo.InvariantCulture);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(bytes);
            CryptographicOperations.ZeroMemory(hash);
        }
    }
}
