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

        void CheckEncoding(string source, string standard, string url)
        {
            foreach (var useUrl in new[] { false, true })
            {
                if (Base64Text.Encode(source, useUrl, out var value) != Base64Text.Result.Text ||
                    value != (useUrl ? url : standard) ||
                    Base64Text.Decode(value, out var decoded) != Base64Text.Result.Text || decoded != source)
                    throw new Exception($"Base64 round trip failed for {source.Length} characters, url={useUrl}");
            }
        }

        CheckEncoding("???>>>!", "Pz8/Pj4+IQ==", "Pz8_Pj4-IQ");
        CheckEncoding("Привет 🌿", "0J/RgNC40LLQtdGCIPCfjL8=", "0J_RgNC40LLQtdGCIPCfjL8");
        CheckEncoding("  ", "ICA=", "ICA");
        var boundary = new string('я', Base64Text.Limit / 8 * 3);
        if (Base64Text.Encode(boundary, false, out var atLimit) != Base64Text.Result.Text ||
            atLimit.Length != Base64Text.Limit || Base64Text.Decode(atLimit, out var restored) != Base64Text.Result.Text ||
            restored != boundary) throw new Exception("Base64 boundary round trip");
        foreach (var (source, expected) in new[] { ("", Base64Text.Result.Empty),
            ("\uD800", Base64Text.Result.Invalid), (boundary + "a", Base64Text.Result.TooLarge) })
            if (Base64Text.Encode(source, true, out var result) != expected || result != "")
                throw new Exception("Base64 input validation");
        Console.WriteLine("PASS: UTF-8 to Base64 and unpadded Base64URL, round trips and byte limits");

        Verify("", Base64Text.Result.Empty);
        Verify(" \r\n", Base64Text.Result.Empty);
        Verify("YWJj", Base64Text.Result.Text, "abc");
        Verify("SGVsbG8", Base64Text.Result.Text, "Hello", true);
        Verify("YWRtaW4=", Base64Text.Result.Text, "admin", true);
        Verify("YQ==", Base64Text.Result.Text, "a", true);
        Verify("SGVs\r\nbG8=\t", Base64Text.Result.Text, "Hello", true);
        foreach (var sample in new[] { "Привет!\r\n\t", "🌿🔑", "password:token", "???>>>", "example!" })
        {
            var standard = Convert.ToBase64String(Encoding.UTF8.GetBytes(sample));
            var url = standard.Replace('+', '-').Replace('/', '_');
            CheckEncoding(sample, standard, url.TrimEnd('='));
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
