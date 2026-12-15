using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;

namespace Skopka.Studio;

internal static class SecurityTools
{
    private static readonly Dictionary<string,string> Pinned = Load();

    private static Dictionary<string,string> Load()
    {
        using var stream = typeof(SecurityTools).Assembly.GetManifestResourceStream("Studio.ToolHashes")!;
        var table = JsonSerializer.Deserialize<Dictionary<string, Dictionary<string,string>>>(stream)!;
        string os = OperatingSystem.IsWindows() ? "win" : OperatingSystem.IsMacOS() ? "osx" : "linux";
        return table.GetValueOrDefault(os + "-" + RuntimeInformation.ProcessArchitecture.ToString().ToLowerInvariant()) ?? [];
    }

    internal static FileStream Verify(string path)
    {
        var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        try
        {
            if (!Pinned.TryGetValue(Path.GetFileName(path), out var hash) ||
                !CryptographicOperations.FixedTimeEquals(SHA256.HashData(stream), Convert.FromHexString(hash)))
                throw new InvalidDataException(Ui.Text("Контрольная сумма утилиты не совпадает. Переустановите Studio."));
            return stream;
        }
        catch { stream.Dispose(); throw; }
    }
}
