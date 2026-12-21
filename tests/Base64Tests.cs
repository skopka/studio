using System.Text;
using Skopka.Studio;

internal static class Base64Tests
{
    internal static void Check()
    {
        void Verify(string input, Base64Text.Result expected, string value = "", bool suggest = false)
        {
            if (Base64Text.Decode(input, out var text) != expected || text != value ||
                Base64Text.LooksEncoded(input) != suggest)
                throw new Exception($"Base64 check failed: expected {expected}, input length {input.Length}");
        }

        Verify("", Base64Text.Result.Empty);
        Verify(" \r\n", Base64Text.Result.Empty);
        Verify("YWJj", Base64Text.Result.Text, "abc");
        Verify("SGVsbG8", Base64Text.Result.Text, "Hello", true);
        Verify("YQ==", Base64Text.Result.Text, "a", true);
        Verify("SGVs\r\nbG8=\t", Base64Text.Result.Text, "Hello", true);
        foreach (var sample in new[] { "Привет!\r\n\t", "🌿🔑", "password:token", "???>>>", "example!" })
        {
            var standard = Convert.ToBase64String(Encoding.UTF8.GetBytes(sample));
            var url = standard.Replace('+', '-').Replace('/', '_');
            foreach (var encoded in new[] { standard, url, standard.TrimEnd('='), url.TrimEnd('=') })
                Verify(encoded, Base64Text.Result.Text, sample, true);
        }
        foreach (var invalid in new[] { "=", "A", "A===", "AA=", "AB==", "ABC=", "AA==a", "123*", "+_AA", "SGVsbG8%" })
            Verify(invalid, Base64Text.Result.Invalid);
        foreach (var binary in new[] { "AA==", "/w==", "cGFzcwAB", "password" })
            Verify(binary, Base64Text.Result.Binary);
        Verify(new string('A', Base64Text.Limit + 1), Base64Text.Result.TooLarge);
        Console.WriteLine("PASS: Base64 and Base64URL decoding, UTF-8 detection, padding, binary and length limits");
    }
}
