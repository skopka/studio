using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using YamlDotNet.RepresentationModel;

namespace Skopka.Studio;

internal record Entry(string Name, string Path, bool Editable, bool IsString, List<Entry> Children);

internal sealed class SecretDocument
{
    public string Filename { get; }
    public List<Entry> Roots { get; }
    public string[] AgeRecipients { get; }
    private byte[] fingerprint;
    private SecretDocument(string filename, byte[] bytes)
    {
        Filename = filename;
        fingerprint = SHA256.HashData(bytes);
        var yaml = new YamlStream();
        using var reader = new StreamReader(new MemoryStream(bytes));
        yaml.Load(reader);
        if (yaml.Documents.Count != 1 || yaml.Documents[0].RootNode is not YamlMappingNode map ||
            !map.Children.TryGetValue(new YamlScalarNode("sops"), out var metadata) ||
            metadata is not YamlMappingNode info || !info.Children.ContainsKey(new YamlScalarNode("mac")))
            throw new InvalidDataException(Ui.Text("Ожидается однодокументный файл SOPS YAML или JSON."));
        AgeRecipients = info.Children.TryGetValue(new YamlScalarNode("age"), out var age) && age is YamlSequenceNode list
            ? list.Children.OfType<YamlMappingNode>()
                .Select(m => m.Children.TryGetValue(new YamlScalarNode("recipient"), out var value) ? value as YamlScalarNode : null)
                .Select(node => node?.Value).OfType<string>().ToArray()
            : [];
        Roots = MapChildren(map, "", 0);
    }

    public static SecretDocument Open(string filename) => new(filename, File.ReadAllBytes(filename));

    private static List<Entry> MapChildren(YamlMappingNode map, string path, int depth)
    {
        var list = new List<Entry>();
        foreach (var (key, value) in map.Children)
        {
            if (key is not YamlScalarNode { Value: string name }) throw new InvalidDataException();
            if (depth == 0 && name == "sops") continue;
            if (name.Contains('[') || name.Contains('\0')) throw new InvalidDataException(Ui.Text("Путь к ключу не поддерживается SOPS CLI."));
            list.Add(Build(name, path + "[\"" + name + "\"]", value, depth + 1));
        }
        return list;
    }

    private static Entry Build(string name, string path, YamlNode value, int depth)
    {
        if (depth > 64) throw new InvalidDataException(Ui.Text("Слишком глубокое дерево."));
        var children = value switch
        {
            YamlMappingNode map => MapChildren(map, path, depth),
            YamlSequenceNode seq => seq.Children.Select((node, i) => Build($"[{i}]", $"{path}[{i}]", node, depth + 1)).ToList(),
            _ => []
        };
        var text = (value as YamlScalarNode)?.Value;
        return new(name, path, text?.StartsWith("ENC[", StringComparison.Ordinal) == true,
            text?.EndsWith(",type:str]", StringComparison.Ordinal) == true, children);
    }

    public async Task<string> Reveal(Entry entry, Library library)
    {
        CheckVersion(Filename);
        var raw = await Run(["decrypt", "--output-type", "json", "--extract", entry.Path, Filename], library);
        return entry.IsString ? JsonSerializer.Serialize(raw, JsonSerializerOptions.Web) : raw;
    }

    public async Task Save(string path, string json, Library library)
    {
        var temp = Path.Combine(Path.GetDirectoryName(Filename)!, ".skopka-" + Guid.NewGuid().ToString("N") + Path.GetExtension(Filename));
        try
        {
            File.Copy(Filename, temp);
            CheckVersion(temp);
            await SetAndVerify(temp, path, json, library);
            var updated = SHA256.HashData(await File.ReadAllBytesAsync(temp));
            CheckVersion(Filename);
            File.Replace(temp, Filename, null);
            fingerprint = updated;
        }
        finally { File.Delete(temp); }
    }

    internal static async Task SetAndVerify(string temp, string path, string json, Library library, bool allowNull = false)
    {
        using var parsed = JsonDocument.Parse(json);
        if (parsed.RootElement.ValueKind is JsonValueKind.Array or JsonValueKind.Object ||
            parsed.RootElement.ValueKind == JsonValueKind.Null && !allowNull)
            throw new InvalidDataException(Ui.Text("Введите строку, число или логическое значение в формате JSON."));
        await Run(["set", "--value-stdin", temp, path], library, json);
        var actual = await Run(["decrypt", "--output-type", "json", "--extract", path, temp], library);
        var matches = parsed.RootElement.ValueKind == JsonValueKind.String
            ? actual == parsed.RootElement.GetString()
            : JsonNode.DeepEquals(JsonNode.Parse(json), JsonNode.Parse(actual));
        if (!matches)
            throw new InvalidDataException(Ui.Text("Проверка сохранённого значения не прошла."));
    }

    private void CheckVersion(string file)
    {
        if (!fingerprint.SequenceEqual(SHA256.HashData(File.ReadAllBytes(file))))
            throw new IOException(Ui.Text("Файл изменился. Откройте его заново."));
    }

    internal static async Task<string> Run(string[] args, Library library, string? input = null)
    {
        var exe = OperatingSystem.IsWindows() ? "sops.exe" : "sops";
        var adjacent = Path.Combine(AppContext.BaseDirectory, exe);
        var executable = adjacent;
        if (OperatingSystem.IsLinux() && !File.Exists(adjacent))
            executable = File.Exists("/usr/bin/sops") ? "/usr/bin/sops" : "/usr/local/bin/sops";
        if (!File.Exists(executable)) throw new FileNotFoundException(Ui.Text(OperatingSystem.IsMacOS() ? "Установите SOPS в Contents/MacOS приложения." : "Установите официальный SOPS рядом со Studio или в системный каталог Linux."));
        // Only release binaries whose contents were verified may receive age keys.
        using var binary = new FileStream(executable, FileMode.Open, FileAccess.Read, FileShare.Read);
        var digest = Convert.ToHexString(await SHA256.HashDataAsync(binary));
        var trusted = OperatingSystem.IsMacOS()
            ? digest is "284EDC64ACF91CA249F227FFA2B444632656E4E1AC02BAA26BED7051A7D51CE5" or "767C0DCB42E052FD6F2AC17D4473ECA6F5FC4910E2B70127F1308D86C606C022"
            : OperatingSystem.IsWindows()
            ? digest is "5E777B1854AB2A6271D8F66375970E1FE3EEA838251C309DE151D16A2BDF13A2" or "BFC95CE0426E78A9DD13A8EF32DB61B0587F45660530CB00ADCDD374BA84FD9E"
            : digest is "14E2E1BA3BEF31E74B70CF0B674F6443C80F6C5F3DF15D05FFC57C34851B4998" or "F66DE6F528DCA946E910D74FA36A62A7714C11D0DB16BD3C9BD8ACF73B66704B";
        if (!trusted) throw new InvalidDataException(Ui.Text("Требуется официальный бинарный файл SOPS 3.12.2."));
        var start = new ProcessStartInfo(executable)
        {
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardInputEncoding = new System.Text.UTF8Encoding(false), StandardOutputEncoding = System.Text.Encoding.UTF8,
            UseShellExecute = false, CreateNoWindow = true
        };
        foreach (var arg in args) start.ArgumentList.Add(arg);
        if (library.Identities.Length > 0) start.Environment["SOPS_AGE_KEY"] = string.Join("\n", library.Identities);
        using var process = Process.Start(start) ?? throw new IOException(Ui.Text("Не удалось запустить SOPS."));
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var output = process.StandardOutput.ReadToEndAsync();
        var errors = process.StandardError.BaseStream.CopyToAsync(Stream.Null);
        try
        {
            if (input != null) await process.StandardInput.WriteAsync(input.AsMemory(), limit.Token);
            process.StandardInput.Close();
            await process.WaitForExitAsync(limit.Token);
            await errors;
            if (process.ExitCode != 0) throw new InvalidOperationException(string.Format(Ui.Text("SOPS {0} завершился с кодом {1}. Проверьте ключ и формат файла."), args[0], process.ExitCode));
            return await output;
        }
        finally { if (!process.HasExited) process.Kill(true); }
    }
}
