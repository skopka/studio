using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Skopka.Studio;
using Avalonia;

#if WINDOWS
if (args is [BrowserHost.Extension, ..])
{
    await BrowserHost.Serve(Console.OpenStandardInput(), Console.OpenStandardOutput(), () => true);
    return;
}
#endif

if (args is ["--linux-keyring"] && OperatingSystem.IsLinux()) { SecurityTests.LinuxKeyringThreads(); return; }
if (args is ["--atomic-files"]) { SecurityTests.AtomicFiles(); return; }
if (args is ["--windows-acl"]) { SecurityTests.WindowsAcl(); return; }
if (args is ["--kdbx-reader"]) { Environment.ExitCode = ImportSafety.Worker(); return; }
if (args is ["--base64"]) { Base64Tests.Check(); return; }
if (args is ["--folders"]) { FolderTests.Check(); return; }

foreach (var (syntax, sample, expected) in new[]
{
    ("JSON", """{"n":"1","flag":false,"id":-1.2e+3,"secret":"ENC[AES256_GCM,data:x]"}""",
        "Key String Key Literal Key Number Key Encrypted"),
    ("JSON5", "{ /* block\ncomment */ name:'a\\'//b', port:0xff, x:null } // end",
        "Comment Comment Key String Key Number Key Literal Comment"),
    ("YAML", "service:\n  url: https://example.org/#id # note\n  token: ENC[AES256_GCM,data:x]\n  desc: |\n    a: b\n  ok: true",
        "Key Key String Comment Key Encrypted Key Literal String Key Literal"),
    (".env", "export A='value#1' # text\r\nPORT=80\r\nB=ENC[AES256_GCM,data:y]", "Literal Key String Comment Key Number Key Encrypted"),
    ("INI", "[main]\nname=\"a;b\";note\non=false", "Key Key String Comment Key Literal"),
    ("JSON", "{\"bad\":\"unfinished", "Key String")
})
{
    var spans = ConfigurationSyntax.Scan(sample, syntax);
    if (string.Join(" ", spans.Select(t => t.Ink)) != expected) throw new Exception("Syntax " + syntax);
    int end = 0;
    foreach (var t in spans)
    {
        if (t.Start < end || t.Length <= 0 || t.Start + t.Length > sample.Length) throw new Exception("Syntax span");
        end = t.Start + t.Length;
    }
}
Console.WriteLine("PASS: syntax highlighting JSON, JSON5, YAML, dotenv, INI and SOPS");

foreach (var (status, tag, expected) in new[] {
    (200, "v99.10.0", "Доступна версия 99.10.0."),
    (200, StudioUpdates.Current.ToString(3), "Более новых версий нет."),
    (200, "0.0.0", "Более новых версий нет."),
    (200, "v1/../../other", "Не удалось определить версию релиза по тегу GitHub."),
    (404, "", "Нет публичного релиза. Возможно, репозиторий пока закрыт."),
    (429, "", "GitHub ограничил доступ. Повторите проверку позже."),
    (500, "", "Не удалось проверить обновления. Попробуйте позже.") })
{
    using var client = new HttpClient(new ReleaseStub(status, tag));
    var result = await StudioUpdates.Check(client, default);
    if (result.IsError != (status != 200 || tag == "v1/../../other") ||
        result.Message != expected || result.Release?.AbsoluteUri != (tag == "v99.10.0" ?
        "https://github.com/skopka/studio/releases/tag/v99.10.0" : null)) throw new Exception("Release check " + tag);
}
using (var feed = JsonDocument.Parse("""
    [{"tag_name":"v0.1.0-beta.2","draft":false,"prerelease":true,"assets":[
      {"name":"Skopka-Studio-win-x64-Setup.exe","state":"uploaded","browser_download_url":"https://example.invalid/fake"}]},
     {"tag_name":"v99.0.0","draft":true,"prerelease":false}]
    """))
{
    const string setup = "Skopka-Studio-win-x64-Setup.exe";
    var beta = StudioUpdates.Select(feed.RootElement, "0.1.0-beta.1", setup);
    var portable = StudioUpdates.Select(feed.RootElement, "0.1.0-beta.1", null);
    if (beta.Package?.AbsoluteUri != StudioUpdates.Repository + "/releases/download/v0.1.0-beta.2/" + setup ||
        portable.Release != beta.Release || portable.Package != null ||
        StudioUpdates.Select(feed.RootElement, "0.1.0-beta.1", "Skopka-Studio-linux-arm64.deb").Package != null ||
        StudioUpdates.Select(feed.RootElement, "0.1.0", setup).Release != null)
        throw new Exception("Distribution or update channel mismatch");
}
Console.WriteLine("PASS: public GitHub update check, version comparison, unavailable release and network errors");

var downloadDir = Directory.CreateTempSubdirectory("studio-update-");
try
{
    var bytes = "test installer"u8.ToArray();
    var hash = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
    const string asset = "Skopka-Studio-win-x64-Setup.exe";
    var dest = Path.Combine(downloadDir.FullName, asset);
    using var feed = JsonDocument.Parse(JsonSerializer.Serialize(new { tag_name = "v0.1.0-beta.2", draft = false,
        prerelease = true, assets = new[] { new { name = asset, state = "uploaded", digest = "sha256:" + hash } } }));
    var update = StudioUpdates.Select(feed.RootElement, "0.1.0-beta.1", asset);
    using var http = new HttpClient(new DownloadStub(bytes));
    using var other = new HttpClient(new DownloadStub(bytes, "https://example.invalid/file"));
    try { await StudioUpdates.Download(other, update, dest, default); throw new Exception("Foreign redirect"); }
    catch (InvalidDataException) { }
    foreach (var bad in new string[] { null, new string('0',64) })
    {
        try { await StudioUpdates.Download(http, update with { Digest = bad }, dest, default); throw new Exception("Bad checksum"); }
        catch (InvalidDataException) { }
    }
    if (downloadDir.GetFiles().Length != 0) throw new Exception("Partial installer");
    var progress = new List<int>();
    await StudioUpdates.Download(http, update, dest, default, progress.Add);
    if (progress.LastOrDefault() != 100) throw new Exception("Missing download progress");
    if (!File.ReadAllBytes(dest).SequenceEqual(bytes)) throw new Exception("Installer download failed");
    try { await StudioUpdates.Download(http, update, dest, default); throw new Exception("Overwrite"); }
    catch (IOException) { }
    Console.WriteLine("PASS: installer download, trusted redirect, SHA-256, cleanup and overwrite refusal");
}
finally { downloadDir.Delete(true); }

#if WINDOWS
if (args is ["--verify-windows-installer", var installerPath])
{
    var data = File.ReadAllBytes(installerPath);
    WindowsInstallerSignature.Verify(new MemoryStream(data), default);
    data[data.Length / 2] ^= 1;
    try
    {
        WindowsInstallerSignature.Verify(new MemoryStream(data), default);
        throw new Exception("Modified signed payload accepted");
    }
    catch (CryptographicException) { }
    Console.WriteLine("PASS: verified Skopka Authenticode signature and rejected modified installer");
    return;
}
#endif

if (args is ["--verify-update-feed"])
{
    using var request = new HttpRequestMessage(HttpMethod.Get, "https://api.github.com/repos/skopka/studio/releases?per_page=30");
    request.Headers.UserAgent.ParseAdd("Skopka-Studio/0.1.0");
    using var result = await StudioUpdates.Client.SendAsync(request);
    result.EnsureSuccessStatusCode();
    using var feed = JsonDocument.Parse(await result.Content.ReadAsByteArrayAsync());
    var installer = "Skopka-Studio-win-x64-Setup.exe";
    var update = StudioUpdates.Select(feed.RootElement, "0.1.0-beta.1", installer);
    var path = Path.Combine(AppContext.BaseDirectory, installer);
    await StudioUpdates.Download(StudioUpdates.Client, update, path, default);
    Console.WriteLine("PASS: verified GitHub installer " + update.Package);
    return;
}

if (OperatingSystem.IsMacOS())
{
    foreach (var hardware in new[] { false, true })
    {
        var sample = RandomNumberGenerator.GetBytes(32);
        using var protection = MacSecurity.Wrap(sample, hardware, out var sealedKey);
        var recovered = new byte[32];
        protection.Recover(sealedKey, recovered);
        if (!sample.SequenceEqual(recovered)) throw new Exception("Mac session key mismatch");
        sealedKey[^1] ^= 1;
        try { protection.Recover(sealedKey, recovered); throw new Exception("Mac accepted modified ciphertext"); }
        catch (CryptographicException) { }
        Console.WriteLine("PASS: macOS session round trip and tamper rejection, enclave=" + protection.Hardware);
    }
    Console.WriteLine("Touch ID availability: " + (await WindowsHello.UnavailableReason() ?? "available"));
}

if (args is ["--linux-tpm", var transport] && OperatingSystem.IsLinux())
{
    var sampleKey = RandomNumberGenerator.GetBytes(32);
    using var tpm = LinuxTpm.Wrap(transport, sampleKey, out var wrapped) ?? throw new Exception("TPM unavailable");
    if (!sampleKey.SequenceEqual(tpm.Recover(wrapped!))) throw new Exception("TPM round trip failed");
    using var other = LinuxTpm.Wrap(transport, sampleKey, out _) ?? throw new Exception("Second TPM session unavailable");
    try { other.Recover(wrapped!); throw new Exception("Another session opened the wrapped key"); }
    catch (CryptographicException) { }
    Console.WriteLine("PASS: TPM OAEP round trip and per-session isolation");
    return;
}

if (args is ["--windows-tpm"] && OperatingSystem.IsWindows())
{
    if (!await Task.Run(SessionKey.HardwareAvailable))
        throw new Exception("Windows TPM round trip failed");
    Console.WriteLine("PASS: Windows platform provider, temporary RSA key and OAEP-SHA256 round trip");
    return;
}

if (args is ["--isolated-x11"] && OperatingSystem.IsLinux() &&
    Environment.GetEnvironmentVariable("STUDIO_TEST_XVFB") == "1")
{
    Environment.ExitCode = ClipboardCheck.Run();
    return;
}

if (args.Contains("--local-api") || args.Contains("--unlock-return") || args.Contains("--windows-help") || args.Contains("--otp"))
{
    AppBuilder.Configure<WindowsLockCheck>().UsePlatformDetect().StartWithClassicDesktopLifetime(args);
    return;
}

if (args.Contains("--windows-powershell") || args.Contains("--windows-lock") || args.Contains("--windows-folders") ||
    args.Contains("--windows-updates") || args.Contains("--windows-tray"))
{
    if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
    Console.WriteLine("Windows Hello: " + (await WindowsHello.UnavailableReason() ?? "available"));
    var ui = new Thread(() => AppBuilder.Configure<WindowsLockCheck>().UsePlatformDetect()
        .StartWithClassicDesktopLifetime(args));
    ui.SetApartmentState(ApartmentState.STA);
    ui.Start();
    ui.Join();
    return;
}

foreach (var (count, word) in new[] { (0,"элементов"), (1,"элемент"), (2,"элемента"), (4,"элемента"),
    (5,"элементов"), (11,"элементов"), (14,"элементов"), (21,"элемент"), (32,"элемента"), (111,"элементов") })
    if (Ui.ItemCount(count) != $"{count} {word}") throw new Exception("Collection count " + count);
Ui.English = true;
if (Ui.ItemCount(1) != "1 item" || Ui.ItemCount(2) != "2 items") throw new Exception("English collection count");
Ui.English = false;

var typed = new Configuration("""{"environment":"sandbox","enabled":true,"count":23}""");
const string literalKey = "stacks/shared/kubernetes/kubeconfig.test.local";
foreach (var document in new[] {
    new Configuration("""{"stacks/shared/kubernetes/kubeconfig.test.local":"literal","stacks/shared/kubernetes/kubeconfig":{"test":{"local":"nested"}}}"""),
    new Configuration("stacks/shared/kubernetes/kubeconfig.test.local: literal\nstacks/shared/kubernetes/kubeconfig:\n  test:\n    local: nested", syntax: "YAML") })
{
    if (document.EditorValue(document.SearchPath(literalKey).Single()) != "literal" ||
        document.EditorValue(document.SearchPath("$." + literalKey).Single()) != "nested" ||
        document.EditorValue(document.SearchPath("$[\"" + literalKey + "\"]").Single()) != "literal")
        throw new Exception("Ambiguous literal search changed canonical path handling");
}
var nestedKeys = new Configuration("""{"a":{"stacks/shared/kubernetes/kubeconfig.test.local":1},"b":{"stacks/shared/kubernetes/kubeconfig.test.local":2},"stacks":{"shared":{"kubernetes":{"example.test":3}}}}""");
if (nestedKeys.SearchPath(literalKey).Length != 2 || nestedKeys.SearchPath("partial").Length != 0 ||
    nestedKeys.EditorValue(nestedKeys.SearchPath("b." + literalKey).Single()) != "2" ||
    nestedKeys.EditorValue(nestedKeys.SearchPath("stacks/shared/kubernetes/example.test").Single()) != "3")
    throw new Exception("Mixed path search");
Console.WriteLine("PASS: literal dotted and slash keys in JSON/YAML, nested paths and canonical disambiguation");

var envField = typed.Root.Route("environment")!.Last();
if (typed.EditorValue(envField) != "sandbox" || typed.EncodeField(envField, "sandbox1") != "\"sandbox1\"" ||
    JsonSerializer.Deserialize<string>(typed.EncodeField(envField, "a\"b\\x")) != "a\"b\\x")
    throw new Exception("String encoding");
foreach (var name in new[] { "enabled", "count" })
{
    try { typed.EncodeField(typed.Root.Route(name)!.Last(), "abc"); throw new Exception("Accepted invalid scalar"); }
    catch (InvalidDataException) { }
}
Console.WriteLine("PASS: unquoted input, escaping and type validation");
var jsonSample = """
    { // collection
      services: [
        {name:'web', port:0x50,}, // main
        /* fallback */ {name:"worker", port:+.75e2}
      ],
      "a.b": [null, true, -Infinity, NaN,],
      \u006Bey: '\x61',
    }
    """;
var outline = new JsonOutline(jsonSample).Parse();
if (outline.Route("services.0")![^1].Comments.Single() != "// main" ||
    outline.Route("$.services[1]")![^1].Comments.Single() != "/* fallback */" ||
    outline.Route("services.1.name")![^1] != outline.Route("$.services[1].name")![^1] ||
    outline.Route("$[\"a.b\"][2]") == null || outline.Route("key") == null || outline.Route("services.2") != null)
    throw new Exception("JSON paths or comments");
foreach (var bad in new[] { "{ a: }", "[0,,1]", "{", "null false", "/*", "01", "'bad\\8'", "[1 2]", "foo()", "{a:1, b}" })
{
    try { new JsonOutline(bad).Parse(); throw new Exception("Accepted invalid JSON5 " + bad); }
    catch (JsonIssue) { }
}
const string broken = "{\r\n a: ]}";
try { new JsonOutline(broken).Parse(); throw new Exception("Missing parse error"); }
catch (JsonIssue issue) when (issue.Position(broken) == (2, 5)) { }
const string escapedSample = """{"\u0417":"\u0417\u0435\u0431\u0440\u0430 \uD83D\uDE00","literal":"\\u0417","syntax":"\u0022\u005C\u000A"}""";
foreach (var mode in Enum.GetValues<JsonLayout>())
{
    var decoded = JsonPresentation.Render(escapedSample, mode, true);
    using var result = JsonDocument.Parse(decoded);
    if (!decoded.Contains("Зебра 😀") || result.RootElement.GetProperty("literal").GetString() != @"\u0417" ||
        result.RootElement.GetProperty("syntax").GetString() != "\"\\\n") throw new Exception("Unicode presentation");
    var changed = JsonPresentation.Render(jsonSample, mode, true);
    var check = new JsonOutline(changed).Parse();
    if (check.Route("services.0")![^1].Comments.Single() != "// main" ||
        check.Route("services.1")![^1].Comments.Single() != "/* fallback */") throw new Exception("Formatting displaced comments");
}
Console.WriteLine("PASS: JSON/JSON5 display, escaped literals and surrogate pairs");
Console.WriteLine("PASS: JSON5 syntax, source position, leading and trailing comments, object and array paths");

{
    var ini = new Configuration("[server]\r\nurl=  'a=b;c' ; comment\r\nport  =42\r\n");
    var env = new Configuration("export NOTE  = \"a=b\nK = x\" # comment\nEMPTY= # blank\nU=\\u0417", syntax: ".env");
    if (ini.Transform(SourceAction.Format) != "[server]\r\nurl = 'a=b;c' ; comment\r\nport = 42\r\n" ||
        env.Transform(SourceAction.Format) != "export NOTE=\"a=b\nK = x\" # comment\nEMPTY= # blank\nU=\\u0417" ||
        env.Supports(SourceAction.DecodeUnicode) || ini.Supports(SourceAction.Compact))
        throw new Exception("Assignment formatting");
    var yaml = new Configuration("# intro\nx:   [true, \"1\", 1] # end\ny: \"\\u0417\"\nz: '\\u0417'\nblock: |\n  line 1\n  line 2\n", syntax: "YAML");
    var pretty = yaml.Transform(SourceAction.Format);
    if (!pretty.Contains("- true") || !pretty.Contains("\"\\u0417\"") || !pretty.Contains("# end"))
        throw new Exception("Formatted YAML");
    var flow = new Configuration(pretty, syntax: "YAML").Transform(SourceAction.Compact);
    var unicodeYaml = new Configuration(flow, syntax: "YAML").Transform(SourceAction.DecodeUnicode);
    if (!unicodeYaml.Contains("[true, \"1\", 1 # end") || !unicodeYaml.Contains("\"З\"") ||
        !unicodeYaml.Contains("'\\u0417'") || !unicodeYaml.Contains("intro") || !unicodeYaml.Contains("end"))
        throw new Exception("Compact YAML and escapes");
    Console.WriteLine("PASS: assignment formatting, YAML comments, flow, block, literal escapes and types");
}

// Requires sops and age-keygen on PATH. Only disposable test data is used.
{
    var model = new Configuration("{left:{a:1, b:2},right:{}, list:[1,2], // order\nflag:true}");
    var left = model.Root.Route("left")!.Last();
    var first = model.Root.Route("left.a")!.Last();
    var right = model.Root.Route("right")!.Last();
    if (model.AtOffset(2) != left || model.AtOffset(first.Start) != first) throw new Exception("Offset mapping");
    var moved = model.ChangeNode(first, null, right, DropAt.Inside, ["$.left.a"]);
    if (moved.Path != "$.right.a" || !moved.Open.Contains(moved.Path) || moved.Result.Root.Route("left.a") != null)
        throw new Exception("Move mapping");
    var swapped = model.ChangeNode(model.Root.Route("list.0")!.Last(), null, model.Root.Route("list.1")!.Last(), DropAt.After, ["$.list[0]"]);
    if (swapped.Path != "$.list[1]" || !swapped.Open.Contains(swapped.Path) || !swapped.Result.Text.Contains("// order"))
        throw new Exception("Move array element");
    try { model.ChangeNode(left, null, first, DropAt.After, []); throw new Exception("Recursive drop"); }
    catch (InvalidDataException) { }
    try { model.ChangeNode(first, "b", null, DropAt.Inside, []); throw new Exception("Duplicate key"); }
    catch (InvalidDataException) { }
    foreach (var (syntax, text, key) in new[] { ("YAML", "db:\n  a: 1\n  b: 2\n", "db.a"),
        ("INI", "[db]\na=one\nb=two\n", "db.a"), (".env", "export a=one\nb=two\n", "a") })
    {
        var lineDoc = new Configuration(text, syntax: syntax);
        var aNode = lineDoc.Root.Route(key)!.Last();
        var changed = lineDoc.ChangeNode(aNode, "other", null, DropAt.Before, []);
        if (!changed.Path.EndsWith(".other")) throw new Exception("Line rename " + syntax);
        var reorder = lineDoc.ChangeNode(aNode, null, lineDoc.Parent(aNode)!.Children[1], DropAt.After, []);
        if (reorder.Result.Text.IndexOf("a") < reorder.Result.Text.IndexOf("b")) throw new Exception("Line reorder");
    }
    Console.WriteLine("PASS: node source spans, rename, move, array rules, duplicate and cycle rejection");
}
{
    foreach (var (syntax, sourceText) in new[] {
        ("JSON", """{"servers":[{"name":"secret","items":[{"x":42,"on":true,"other":null}]}]}"""),
        ("JSON5", "{servers:[{name:'secret',items:[{x:42,on:true,other:null}],}],}"),
        ("YAML", "servers:\n  - name: secret\n    items:\n      - x: 42\n        on: true\n        other: null\n") })
    {
        var original = new Configuration(sourceText, syntax: syntax);
        var node = original.Root.Route("servers.0")!.Last();
        var copy = original.EditChildren(node, new(NodeCommand.Duplicate), ["$.servers[0].name"]);
        if (copy.Path != "$.servers[1]" || !copy.Open.Contains("$.servers[1].name") ||
            !copy.Result.Raw(copy.Result.Root.Route("servers.1.name")!.Last()).Contains("secret")) throw new Exception("Deep duplicate");
        var template = original.EditChildren(node, new(NodeCommand.Template), []);
        var branch = template.Result.Root.Route("servers.1")!.Last();
        if (template.Result.Raw(branch).Contains("secret") ||
            template.Result.Raw(branch.Route("items.0.on")!.Last()) != "false" ||
            template.Result.Raw(branch.Route("items.0.x")!.Last()) != "0" ||
            template.Result.Raw(branch.Route("items.0.other")!.Last()) != "null") throw new Exception("Deep template");
        var deleted = template.Result.EditChildren(template.Result.Root.Route("servers.0")!.Last(), new(NodeCommand.Remove),
            ["$.servers[1].name"]);
        if (!deleted.Open.SetEquals(["$.servers[0].name"]) || deleted.Result.Text.Contains("secret")) throw new Exception("Delete mapping");
        var removedName = original.EditChildren(node.Route("name")!.Last(), new(NodeCommand.Remove), []).Result;
        if (removedName.Root.Route("servers.0.items.0.x") == null || removedName.Text.Contains("secret")) throw new Exception("Remove first field");
        var added = original.EditChildren(node, new(NodeCommand.Add, "extra", NodeType.Array), []).Result;
        var array = added.Root.Route("servers.0.extra")!.Last();
        var withObject = added.EditChildren(array, new(NodeCommand.Add, Type: NodeType.Object), []).Result;
        if (withObject.Root.Route("servers.0.extra.0")?.Last().Shape != '{') throw new Exception("Add nested array item");
        Console.WriteLine("PASS: nested template, duplicate, delete, new array and object " + syntax);
    }
    foreach (var syntax in new[] { "INI", ".env" })
    {
        var original = new Configuration("NAME=test\n", syntax: syntax);
        var clone = original.EditChildren(original.Root.Children.Single(), new(NodeCommand.Template, "NEW"), []).Result;
        var next = clone.EditChildren(clone.Root, new(NodeCommand.Add, "EXTRA", Value: "text"), []).Result;
        if (next.Root.Children.Count != 3 || next.Raw(next.Root.Children[1]) != "\"\"") throw new Exception("Flat template");
    }
}
var root = Directory.CreateTempSubdirectory("skopka-test-").FullName;
try
{
    {
        var profile = Directory.CreateDirectory(Path.Combine(root, "profile")).FullName;
        var installation = Directory.CreateDirectory(Path.Combine(root, "installation")).FullName;
        var preference = Path.Combine(profile, "language.txt");
        var installed = Path.Combine(installation, "studio.language");
        void CheckLanguage(bool english, string scenario)
        {
            Ui.LoadLanguage(profile, installation);
            if (Ui.English != english) throw new Exception("Startup language: " + scenario);
        }
        var previousLanguage = Ui.English;
        try
        {
            File.WriteAllText(installed, "en");
            CheckLanguage(false, "portable ignores setup default");
            File.WriteAllText(Path.Combine(installation, "studio.install"), "test");
            CheckLanguage(true, "English setup");
            if (File.Exists(preference)) throw new Exception("Setup default persisted as user preference");
            File.WriteAllText(preference, "ru");
            CheckLanguage(false, "Russian preference overrides English setup");
            File.WriteAllText(preference, "en");
            File.WriteAllText(installed, "ru");
            CheckLanguage(true, "English preference survives Russian setup");
            File.Delete(preference);
            CheckLanguage(false, "Russian setup");
            File.WriteAllText(installed, "unknown");
            CheckLanguage(false, "invalid setup language");
            File.Delete(installed);
            CheckLanguage(false, "legacy installation");
            Console.WriteLine("PASS: setup language, explicit preference, portable and legacy startup");
        }
        finally { Ui.English = previousLanguage; }
    }
    if (OperatingSystem.IsLinux()) SecurityTests.LinuxKeyringThreads();
    Base64Tests.Check();
    FolderTests.Check();
    CredentialConversionTests.Check(root);
    SecurityTests.Check(root);
    void ExpectBusy()
    {
        try { using var duplicate = StudioLock.Start(root); throw new Exception("Duplicate startup allowed"); }
        catch (StudioInUseException ex) when (!ex.Message.Contains(root)) { }
    }
    using (StudioLock.Start(root)) ExpectBusy();
    using (StudioLock.Acquire(Path.Combine(root, "vault.bin.lock"))) ExpectBusy();
    using (StudioLock.Start(root))
    using (var first = new Vault(Path.Combine(root, "vault.bin"), "test passphrase", true))
    {
        try { using var duplicate = new Vault(Path.Combine(root, "vault.bin"), "test passphrase", false);
            throw new Exception("Duplicate vault open allowed"); }
        catch (StudioInUseException ex) when (!ex.Message.Contains(root)) { }
    }
    Console.WriteLine("PASS: duplicate startup, legacy vault lock, restart and late contention");
    var keyFile = Path.Combine(root, "age.txt");
    Run("age-keygen", ["-pq=false", "-o", keyFile]);
    var recipient = Run("age-keygen", ["-y", keyFile]).Trim();
    var identity = File.ReadAllLines(keyFile).Single(l => l.StartsWith("AGE-SECRET-KEY-1"));
    var vaultPath = Path.Combine(root, "vault");
    var file = Path.Combine(root, "secret.yaml");
    File.WriteAllText(file, Run("sops", ["encrypt", "--age", recipient, "--filename-override", file], "app:\n  tokens: [before]\n  port: 80\n"));
    using var manager = new SecretManager(vaultPath);
    // The original format had only Identities and Files in its encrypted payload.
    var legacy = "{\"Identities\":[],\"Files\":[]}"u8.ToArray();
    void WriteLegacy(byte[] legacy, string version = "SKOPKA01", string destination = null)
    {
        var envelope = RandomNumberGenerator.GetBytes(52 + legacy.Length);
        Encoding.ASCII.GetBytes(version).CopyTo(envelope, 0);
        var derived = Rfc2898DeriveBytes.Pbkdf2("test passphrase", envelope.AsSpan(8, 16), 600_000, HashAlgorithmName.SHA256, 32);
        using (var cipher = new AesGcm(derived, 16))
            cipher.Encrypt(envelope.AsSpan(24, 12), legacy, envelope.AsSpan(52), envelope.AsSpan(36, 16), envelope.AsSpan(0, 8));
        File.WriteAllBytes(destination ?? vaultPath, envelope);
    }
    var oldId = Guid.NewGuid();
    WriteLegacy(JsonSerializer.SerializeToUtf8Bytes(new
    {
        Identities = new[] { identity }, Files = new[] { file },
        Secrets = new[] { new { Title = new { Id = oldId, Project = "Old", Name = "Token" }, Value = "old secret" } }
    }));
    manager.Unlock("test passphrase");
    if (manager.ReadValue(oldId) != "old secret" || manager.FindSecrets("Old", "").Single().Kind != SecretKind.Token ||
        manager.KeyCount != 1 || manager.Files.Single() != file) throw new Exception("Legacy entry lost");
    var migratedKey = manager.FindSecrets("SOPS", "").Single();
    if (manager.ReadValue(migratedKey.Id) != identity) throw new Exception("Legacy age key lost");
    manager.SetLinks(oldId, [migratedKey.Id]);
    manager.Lock();
    manager.Unlock("test passphrase");
    if (manager.Related(oldId).Single() != migratedKey.Id || manager.ReadValue(migratedKey.Id) != identity)
        throw new Exception("Migration did not persist");
    manager.Lock();
    WriteLegacy(JsonSerializer.SerializeToUtf8Bytes(new
    {
        Identities = Array.Empty<string>(), Files = new[] { file },
        Secrets = new[] { new ProjectSecret(new SecretTitle(oldId, "Existing", "Account", SecretKind.Login), "password") }
    }), "SKOPKA02");
    manager.Unlock("test passphrase");
    if (manager.Projects.Single(p => p.Name == "Existing").Entries.Single() != oldId || manager.Files.Single() != file)
        throw new Exception("Typed vault project migration failed");
    manager.Lock();
    var projectId = Guid.NewGuid();
    WriteLegacy(JsonSerializer.SerializeToUtf8Bytes(new
    {
        Identities = Array.Empty<string>(), Files = new[] { file },
        Secrets = new[] { new ProjectSecret(new SecretTitle(oldId, "Legacy", "Hidden account", SecretKind.Login), "hidden value") },
        Projects = new[] { new StudioProject(projectId, "Legacy", "visible description") { Entries = [oldId], Files = [file] } }
    }), "SKOPKA03");
    manager.Unlock("test passphrase");
    if (manager.Projects.Single(p => p.Id == projectId).Entries.Single() != oldId)
        throw new Exception("Legacy project membership lost");
    manager.SelectProject(projectId);
    manager.Lock();
    var catalogPath = Path.Combine(root, "projects.json");
    var catalogText = File.ReadAllText(catalogPath);
    if (!catalogText.Contains("visible description") || catalogText.Contains(oldId.ToString()) ||
        catalogText.Contains("Hidden account") || catalogText.Contains("hidden value") || catalogText.Contains("Entries") ||
        catalogText.Contains(identity)) throw new Exception("Invalid public project data");
    using (var cold = new SecretManager(vaultPath))
    {
        if (cold.CurrentProject?.Id != projectId || cold.Files.Single() != file ||
            cold.CurrentProject.Entries.Length != 0 || cold.AllTitles.Length != 0) throw new Exception("Cold project access failed");
        var before = File.ReadAllBytes(vaultPath);
        cold.SaveProject(cold.CurrentProject with { Name = "Renamed offline" });
        if (!before.SequenceEqual(File.ReadAllBytes(vaultPath))) throw new Exception("Locked edit rewrote vault");
        cold.Unlock("test passphrase");
        if (cold.FindSecrets(null, "").Single().Project != "Renamed offline" || cold.ReadValue(oldId) != "hidden value")
            throw new Exception("Offline rename broke membership");
        cold.Lock();
        cold.DeleteProject(projectId);
        cold.Unlock("test passphrase");
        if (cold.ReadValue(oldId) != "hidden value" || cold.FindSecrets(null, "").Single().Project != "")
            throw new Exception("Locked deletion lost a secret");
    }
    // The original manager still has its own in-memory snapshot of the legacy project.
    manager.DeleteProject(projectId);
    Console.WriteLine("PASS: public catalog, locked edits, encrypted memberships, v3 migration");
    WriteLegacy(legacy);
    manager.Unlock("test passphrase");
    if (manager.FindSecrets(null, "").Length != 0) throw new Exception("Legacy container not empty");
    manager.LockScreen();
    if (manager.IsOpen || manager.ScreenLocked) throw new Exception("Password-only lock failed");
    manager.Unlock("test passphrase");
    manager.Lock();
    foreach (var invalidPin in new[] { "123", "123456789", "123a", "123４" })
    {
        try { manager.EnablePin(invalidPin); throw new Exception("Invalid PIN accepted"); }
        catch (InvalidOperationException) { }
        if (manager.HasPin) throw new Exception("Invalid PIN persisted");
    }
    manager.EnablePin("0123");
    manager.LockScreen();
    if (await manager.ResumeWithHello(0) || !manager.Resume("0123"))
        throw new Exception("Four-digit PIN or disabled Hello failed");
    manager.UpdatePin("0123", "012345");
    var pinPath = Path.Combine(root, "studio-pin.bin");
    byte[] ReadProfile()
    {
        var data = File.ReadAllBytes(pinPath);
        if (!OperatingSystem.IsWindows()) return data;
        if (!data.AsSpan().StartsWith("SPIN1"u8)) throw new Exception("Unprotected PIN verifier");
        return ProtectedData.Unprotect(data[5..], null, DataProtectionScope.CurrentUser);
    }
    var record = ReadProfile();
    if (record.Length != 49) throw new Exception("PIN profile contains unexpected metadata");
    File.WriteAllBytes(pinPath, [..record[..48], 6, 1]);
    if (!manager.HelloEnabled) throw new Exception("Legacy Hello flag unreadable");
    if (!ReadProfile().SequenceEqual(record[..48].Append((byte)1)))
        throw new Exception("Legacy PIN length not removed from profile");
    var oldPinVault = Path.Combine(root, "old-pin.bin");
    WriteLegacy(JsonSerializer.SerializeToUtf8Bytes(new
    {
        Secrets = Array.Empty<ProjectSecret>(), Links = Array.Empty<SecretLink>(), Memberships = new { },
        Pin = new { Salt = record[..16], Hash = record[16..48], Digits = 6, Hello = true },
        Extra = "keep this field"
    }), "SKOPKA04", oldPinVault);
    using (var upgraded = new SecretManager(oldPinVault))
    {
        upgraded.Unlock("test passphrase");
        var savedPinVault = File.ReadAllBytes(oldPinVault);
        var decoded = new byte[savedPinVault.Length - 52];
        using var cipher = new AesGcm(Rfc2898DeriveBytes.Pbkdf2("test passphrase", savedPinVault.AsSpan(8, 16),
            600_000, HashAlgorithmName.SHA256, 32), 16);
        cipher.Decrypt(savedPinVault.AsSpan(24, 12), savedPinVault.AsSpan(52), savedPinVault.AsSpan(36, 16),
            decoded, savedPinVault.AsSpan(0, 8));
        using var migrated = JsonDocument.Parse(decoded);
        if (migrated.RootElement.GetProperty("Pin").TryGetProperty("Digits", out _) ||
            migrated.RootElement.GetProperty("Extra").GetString() != "keep this field" || !upgraded.UsePinForSecrets)
            throw new Exception("Legacy PIN migration did not preserve the vault without the length hint");
        upgraded.LockScreen();
        if (!upgraded.Resume("012345") || !upgraded.IsOpen) throw new Exception("Migrated PIN failed");
    }
    Console.WriteLine("PASS: removed legacy PIN length from profile and vault, preserving PIN and Hello");
    File.WriteAllBytes(pinPath, record[..48]);
    if (manager.HelloEnabled) throw new Exception("Legacy PIN settings failed");
    manager.LockScreen();
    if (!manager.Resume("012345") || manager.IsOpen) throw new Exception("Studio PIN opened an unauthenticated vault");
    try { manager.SetUsePinForSecrets(true); throw new Exception("Changed policy without master password"); }
    catch (InvalidOperationException) { }
    manager.Unlock("test passphrase");
    if (manager.UsePinForSecrets) throw new Exception("Secret PIN should be opt-in");
    manager.LockScreen();
    if (!manager.Resume("012345") || manager.IsOpen) throw new Exception("Secret access retained with option off");
    manager.Unlock("test passphrase");
    manager.SetUsePinForSecrets(true);
    foreach (var requested in new string[] { "654321", null })
    {
        try { manager.UpdatePin("111111", requested); throw new Exception("Wrong PIN allowed modification"); }
        catch (InvalidOperationException) { }
    }
    manager.UpdatePin("012345", "654321");
    manager.LockScreen();
    if (manager.Resume("012345") || !manager.Resume("654321") || !manager.IsOpen)
        throw new Exception("Rotated PIN or vault association failed");
    manager.UpdatePin("654321", null);
    if (manager.HasPin || manager.UsePinForSecrets) throw new Exception("PIN removal failed");
    manager.EnablePin("012345");
    manager.ConfirmMasterPassword("test passphrase");
    manager.SetUsePinForSecrets(true);
    var configuredVault = File.ReadAllBytes(vaultPath);
    manager.LockScreen();
    try { manager.FindSecrets(null, ""); throw new Exception("Locked session exposed metadata"); }
    catch (InvalidOperationException) { }
    if (manager.Resume("987654") || manager.AttemptsLeft != 4 || !manager.Resume("012345"))
        throw new Exception("PIN resume failed");
    manager.LockScreen();
    for (var attempt = 0; attempt < 5; attempt++)
    {
        manager.LockScreen();
        if (manager.Resume("987654")) throw new Exception("Wrong PIN accepted");
    }
    if (manager.IsOpen || !manager.HasPin || manager.ScreenLocked || manager.Resume("012345"))
        throw new Exception("Attempt limit failed");
    if (!configuredVault.SequenceEqual(File.ReadAllBytes(vaultPath))) throw new Exception("Screen lock rewrote vault");
    manager.Unlock("test passphrase");
    manager.LockScreen();
    if (!manager.Resume("012345")) throw new Exception("Master password did not reactivate configured PIN");
    manager.Lock();
    if (!manager.HasPin || manager.Resume("012345")) throw new Exception("Full lock retained PIN access");
    using (var restarted = new SecretManager(vaultPath))
    {
        if (restarted.KnownSecretPinSetting != true || restarted.CanResumeVault || restarted.CanConfigureSecrets)
            throw new Exception("PIN indicator not restored independently of unlock");
        if (!restarted.HasPin || restarted.Resume("012345")) throw new Exception("PIN available before master password");
        restarted.Unlock("test passphrase");
        restarted.LockScreen();
        if (restarted.IsOpen || !restarted.Resume("012345") || !restarted.IsOpen || restarted.CanConfigureSecrets) throw new Exception("PIN lost after restart");
        try { restarted.SetUsePinForSecrets(false); throw new Exception("PIN allowed policy change"); }
        catch (InvalidOperationException) { }
        try { restarted.ConfirmMasterPassword("wrong"); throw new Exception("Wrong password accepted"); }
        catch (CryptographicException) { }
        restarted.ConfirmMasterPassword("test passphrase");
        restarted.SetUsePinForSecrets(false);
        restarted.LockScreen();
        if (!restarted.Resume("012345") || restarted.IsOpen) throw new Exception("Opt-out failed");
    }
    using (var disabled = new SecretManager(vaultPath))
        if (disabled.KnownSecretPinSetting != false) throw new Exception("Stale PIN indicator after opt-out");
    var indicator = vaultPath + ".pin-state";
    var hint = File.ReadAllBytes(indicator);
    hint[^1] = 1;
    File.WriteAllBytes(indicator, hint);
    using (var forged = new SecretManager(vaultPath))
    {
        if (forged.Resume("012345")) throw new Exception("PIN hint bypassed initial master password");
        forged.Unlock("test passphrase");
        if (forged.UsePinForSecrets || forged.KnownSecretPinSetting != false) throw new Exception("PIN hint changed vault policy");
        forged.LockScreen();
        if (forged.CanResumeVault) throw new Exception("PIN hint granted quick unlock");
    }
    Console.WriteLine("PASS: PIN display survives restart, vault overrides stale hints");
    manager.Unlock("test passphrase");
    const string sample = "  demo\nvalue  ";
    var saved = manager.AddSecret("Infra", "Deploy token", sample);
    manager.AddSecret("Billing", "Deploy token", "other");
    var account = manager.SaveEntry(new ProjectSecret(new SecretTitle(Guid.Empty, "Work", "GitLab", SecretKind.Login), "password")
        { Details = new SecretDetails { Login = "user", Note = "visible note", Favorite = true, Tags = " QA env;qa ENV, private-tag-check " }, PrivateNote = "hidden note" }, []);
    if (manager.FindSecrets(null, "PRIVATE-TAG").Single().Id != account.Id ||
        !manager.TagIndex[account.Id].SequenceEqual(new[] { "QA env", "private-tag-check" }) ||
        File.ReadAllText(catalogPath).Contains("private-tag-check"))
        throw new Exception("Tag privacy, search or deduplication failed");
    var ssh = manager.SaveEntry(new ProjectSecret(new SecretTitle(Guid.Empty, "Work", "Laptop", SecretKind.Ssh), "private key")
        { Passphrase = "phrase" }, [account.Id, saved.Id]);
    var note = manager.SaveEntry(new ProjectSecret(new SecretTitle(Guid.Empty, "Work", "Recovery", SecretKind.Note), "line1\nline2"), [account.Id]);
    var tracked = manager.SaveEntry(new ProjectSecret(new SecretTitle(Guid.Empty, "Work", "History test"), "revision-0"), [account.Id]);
    for (int i = 1; i <= 12; i++)
        manager.SaveEntry(new ProjectSecret(tracked, $"revision-{i}") { PrivateNote = $"note-{i}" }, [account.Id]);
    manager.SaveEntry(new ProjectSecret(tracked, "revision-12") { PrivateNote = "note-12" }, [account.Id]);
    manager.Lock();
    manager.Unlock("test passphrase");
    var history = manager.History(tracked.Id);
    if (history.Length != 10 || manager.HistoricalValue(tracked.Id, history.Last().Id, SecretField.Value) != "revision-2" ||
        manager.HistoricalValue(tracked.Id, history.First().Id, SecretField.PrivateNote) != "note-11" ||
        history[0].Fields.Length != 2 || File.ReadAllText(catalogPath).Contains("revision-"))
        throw new Exception("History limit, no-op or privacy");
    manager.RestoreRevision(tracked.Id, history.Last().Id);
    if (manager.ReadValue(tracked.Id) != "revision-2" || manager.Related(tracked.Id).Single() != account.Id ||
        manager.HistoricalValue(tracked.Id, manager.History(tracked.Id)[0].Id, SecretField.Value) != "revision-12")
        throw new Exception("History lost on restore");
    foreach (bool include in new[] { false, true })
    {
        var path = Path.Combine(root, $"history-{include}.skopka");
        manager.Export(path, "export-hist-test", [manager.Projects.Single(p => p.Name == "Work").Id], false, include);
        var exported = Vault.ReadExport(path, "export-hist-test").Secrets.Single(e => e.Title.Id == tracked.Id);
        if (exported.History.Length != (include ? 10 : 0)) throw new Exception("History export");
    }
    var originalFields = manager.History(tracked.Id)[1].Fields;
    if (manager.Differences(tracked.Id, manager.History(tracked.Id)[0].Id).Length != 2)
        throw new Exception("Incorrect revision comparison");
    manager.DeleteHistory(tracked.Id, manager.History(tracked.Id)[0].Id);
    if (!manager.History(tracked.Id)[0].Fields.SequenceEqual(originalFields)) throw new Exception("History summary changed");
    if (manager.History(tracked.Id).Length != 9) throw new Exception("Single revision deletion");
    manager.SetLinks(tracked.Id, []);
    manager.SetLinks(tracked.Id, [account.Id], asChild: true);
    if (!manager.IsChild(tracked.Id)) throw new Exception("Parent selection");
    var otherParent = manager.SaveEntry(new ProjectSecret(new SecretTitle(Guid.Empty, "Work", "Other parent"), "test"),
        [tracked.Id], newAsChild: false);
    if (!manager.IsChild(tracked.Id) || manager.IsChild(otherParent.Id)) throw new Exception("New parent direction");
    manager.DeleteEntry(otherParent.Id);
    manager.DeleteEntry(tracked.Id);
    Console.WriteLine("PASS: encrypted history limit, no-op, restore, links, export and deletion");
    foreach (var algorithm in SecretGenerator.Algorithms)
    {
        var generated = SecretGenerator.Ssh(algorithm);
        var packet = LocalAgent.IdentityPacket(generated.Private);
        if (packet[4] != 17 || System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(packet) != packet.Length - 4)
            throw new Exception("Invalid agent request");
        CryptographicOperations.ZeroMemory(packet);
        var temporary = Path.Combine(root, "test-ssh-" + algorithm.Replace(" ", ""));
        if (OperatingSystem.IsWindows())
        {
            var permissions = new System.Security.AccessControl.FileSecurity();
            permissions.SetAccessRuleProtection(true, false);
            permissions.AddAccessRule(new System.Security.AccessControl.FileSystemAccessRule(
                System.Security.Principal.WindowsIdentity.GetCurrent().User!,
                System.Security.AccessControl.FileSystemRights.FullControl, System.Security.AccessControl.AccessControlType.Allow));
            using var stream = new FileInfo(temporary).Create(FileMode.CreateNew, System.Security.AccessControl.FileSystemRights.Write,
                FileShare.None, 4096, FileOptions.None, permissions);
            stream.Write(Encoding.UTF8.GetBytes(generated.Private));
        }
        else
        {
            using var stream = new FileStream(temporary, new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write,
                UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite });
            stream.Write(Encoding.UTF8.GetBytes(generated.Private));
        }
        if (Run("ssh-keygen", ["-y", "-P", "", "-f", temporary]).Trim() != generated.Public)
            throw new Exception("SSH pair mismatch: " + algorithm);
        var original = await SecretGenerator.Import(await SecretGenerator.ReadKeyFile(temporary), SecretKind.Ssh);
        if (original?.Pair.Public != generated.Public) throw new Exception("Plain import mismatch: " + algorithm);
        Run("ssh-keygen", ["-p", "-P", "", "-N", "test-only", "-f", temporary]);
        var encryptedSsh = await SecretGenerator.ReadKeyFile(temporary);
        if (await SecretGenerator.Import(encryptedSsh, SecretKind.Ssh) != null) throw new Exception("Missing passphrase request");
        try { await SecretGenerator.Import(encryptedSsh, SecretKind.Ssh, "incorrect"); throw new Exception("Wrong passphrase accepted"); }
        catch (InvalidDataException) { }
        var imported = await SecretGenerator.Import(encryptedSsh, SecretKind.Ssh, "test-only");
        if (imported?.Pair.Public != generated.Public || imported.Algorithm != algorithm ||
            !(await File.ReadAllBytesAsync(temporary)).SequenceEqual(encryptedSsh))
            throw new Exception("Protected import mismatch: " + algorithm);
        File.WriteAllText(temporary, imported.Pair.Private);
        if (Run("ssh-keygen", ["-y", "-P", "", "-f", temporary]).Trim() != generated.Public)
            throw new Exception("Imported key requires password: " + algorithm);
        var protectedPath = temporary + ".protected";
        var protectedText = await SecretGenerator.ProtectPrivateKey(SecretKind.Ssh, imported.Pair.Private, "file-test");
        SecretGenerator.WriteKey(protectedPath, protectedText, true);
        SecretGenerator.WriteKey(temporary + ".pub", imported.Pair.Public, false);
        if (Run("ssh-keygen", ["-y", "-P", "file-test", "-f", protectedPath]).Trim() != File.ReadAllText(temporary + ".pub").Trim() ||
            await SecretGenerator.Import(await File.ReadAllBytesAsync(protectedPath), SecretKind.Ssh) != null)
            throw new Exception("Protected SSH export mismatch: " + algorithm);
        if (!OperatingSystem.IsWindows() && File.GetUnixFileMode(protectedPath) != (UnixFileMode.UserRead | UnixFileMode.UserWrite))
            throw new Exception("Key permissions");
        try { SecretGenerator.WriteKey(protectedPath, "overwrite", true); throw new Exception("Replaced existing key"); }
        catch (IOException) { }
        Console.WriteLine("PASS: SSH import " + algorithm);
    }
    await CheckAgent(root);
    var agePair = await SecretGenerator.Age();
    if (Run("age-keygen", ["-y"], agePair.Private + "\n").Trim() != agePair.Public)
        throw new Exception("age pair mismatch");
    var ageText = "# public key: deliberately ignored\n" + agePair.Private + "\n";
    var importedAge = await SecretGenerator.Import(Encoding.UTF8.GetBytes(ageText), SecretKind.Age);
    if (importedAge?.Pair != agePair) throw new Exception("Age import mismatch");
    try { await SecretGenerator.Import(Encoding.UTF8.GetBytes(ageText + ageText), SecretKind.Age); throw new Exception("Ambiguous age file"); }
    catch (InvalidDataException) { }
    if (File.Exists(Path.Combine(AppContext.BaseDirectory, "age-plugin-batchpass.exe")))
    {
        var armor = Run("age", ["-a", "-e", "-j", "batchpass"], ageText);
        var data = Encoding.ASCII.GetBytes(armor);
        if (await SecretGenerator.Import(data, SecretKind.Age) != null ||
            (await SecretGenerator.Import(data, SecretKind.Age, "test-only"))?.Pair != agePair)
            throw new Exception("Protected age import mismatch");
        var protectedAge = await SecretGenerator.ProtectPrivateKey(SecretKind.Age, agePair.Private, "file-test");
        SecretGenerator.WriteKey(Path.Combine(root, "export.age"), protectedAge, true);
        var roundTrip = await SecretGenerator.Import(await File.ReadAllBytesAsync(Path.Combine(root, "export.age")), SecretKind.Age, "file-test");
        if (roundTrip?.Pair != agePair) throw new Exception("Protected age export mismatch");
        Console.WriteLine("PASS: protected age import and export");
    }
    if (SecretGenerator.Token().Length != 64 || SecretGenerator.Password(32, false).Any(c => !char.IsAsciiLetterOrDigit(c)))
        throw new Exception("Unexpected generator output");
    Console.WriteLine("PASS: SSH key pairs verified by OpenSSH, age, token and password");
    await manager.ImportKeys(keyFile);
    await manager.ImportKeys(keyFile);
    if (manager.KeyCount != 1 || manager.FindSecrets(null, "").Single(t => t.Kind == SecretKind.Age).Project != "")
        throw new Exception("Duplicate or assigned age import");
    manager.OpenFile(file);
    var loose = manager.AddSecret("", "Temporary", "value");
    manager.SelectProject(Guid.Empty);
    if (manager.FindSecrets(null, "").Length != 2 || manager.Files.Single() != file || manager.KeyCount != 1 ||
        manager.Projects.Any(p => p.Id == Guid.Empty)) throw new Exception("Unassigned filter failed");
    var unassignedPath = Path.Combine(root, "unassigned.skopka");
    manager.Export(unassignedPath, "independent export password", [Guid.Empty], false);
    var unassigned = Vault.ReadExport(unassignedPath, "independent export password");
    if (unassigned.Projects.Length != 0 || !unassigned.Secrets.Any(e => e.Title == loose) ||
        unassigned.Secrets.Length != 2 || unassigned.Files.Single() != file)
        throw new Exception("Unassigned export failed");
    var left = manager.SaveProject(new StudioProject(Guid.Empty, "Left") { Entries = [loose.Id], Files = [file] });
    try { manager.SaveProject(new StudioProject(Guid.Empty, "Duplicate file") { Files = [file] }); throw new Exception("Allowed two owners"); }
    catch (InvalidOperationException) { }
    var right = manager.SaveProject(new StudioProject(Guid.Empty, "Right") { Entries = [loose.Id] });
    manager.SelectProject(left.Id);
    for (int i = 0; i < 13; i++) manager.RememberConfiguration(Path.Combine(root, $"{i}.ini"));
    if (manager.RecentFiles.Length != 10 || !manager.RecentFiles[0].EndsWith("12.ini")) throw new Exception("Recent limit");
    manager.SelectProject(right.Id);
    if (manager.RecentFiles.Length != 0) throw new Exception("Recent scope");
    manager.RememberConfiguration(Path.Combine(root, "10.ini"));
    manager.RememberConfiguration(Path.Combine(root, "right.json"));
    manager.SelectProject(null);
    if (manager.RecentFiles.Length != 10 || manager.RecentFiles.Distinct().Count() != 10 ||
        !manager.RecentFiles[0].EndsWith("right.json") || !manager.RecentFiles[1].EndsWith("10.ini"))
        throw new Exception("Merged recent files");
    manager.SelectProject(Guid.Empty);
    var moveTarget = manager.SaveProject(new StudioProject(Guid.Empty, "Destination"));
    try { manager.DeleteProject(left.Id, left.Id); throw new Exception("Allowed self transfer"); }
    catch (InvalidOperationException) { }
    manager.DeleteProject(left.Id, moveTarget.Id);
    manager.Lock();
    try { manager.DeleteProject(moveTarget.Id, right.Id); throw new Exception("Allowed locked transfer"); }
    catch (InvalidOperationException) { }
    manager.Unlock("test passphrase");
    var moved = manager.Projects.Single(p => p.Id == moveTarget.Id);
    if (moved.Entries.Single() != loose.Id || moved.Files.Single() != file)
        throw new Exception("Transfer did not persist");
    manager.DeleteProject(moveTarget.Id, right.Id);
    var sharedTarget = manager.Projects.Single(p => p.Id == right.Id);
    if (sharedTarget.Entries.Single() != loose.Id || sharedTarget.Files.Single() != file)
        throw new Exception("Duplicate transfer");
    if (manager.Files.Count != 0 || manager.FindSecrets(null, "").Any(t => t.Id == loose.Id))
        throw new Exception("Shared objects lost last project early");
    var uniquePath = Path.Combine(root, "unique.yaml");
    File.Copy(file, uniquePath);
    manager.SelectProject(null);
    var owned = manager.AddSecret("Discard", "Unique", "delete me");
    manager.SetLinks(owned.Id, [loose.Id]);
    var discard = manager.Projects.Single(p => p.Name == "Discard");
    manager.SelectProject(discard.Id);
    manager.OpenFile(uniquePath);
    manager.SaveProject(discard with { Entries = [owned.Id, loose.Id], Files = [uniquePath] });
    try { manager.DeleteProjectContents(discard.Id, "discard"); throw new Exception("Incorrect confirmation accepted"); }
    catch (InvalidOperationException) { }
    manager.Lock();
    try { manager.DeleteProjectContents(discard.Id, "Discard"); throw new Exception("Allowed locked deletion"); }
    catch (InvalidOperationException) { }
    manager.Unlock("test passphrase");
    manager.DeleteProjectContents(discard.Id, "Discard");
    manager.Lock();
    manager.Unlock("test passphrase");
    if (manager.EntryIds.Contains(owned.Id) || manager.Related(loose.Id).Contains(owned.Id) ||
        manager.ReadValue(loose.Id) != "value" || manager.AllFiles.Single() != file ||
        !File.Exists(uniquePath) || manager.CurrentProject != null || manager.Projects.Any(p => p.Id == discard.Id))
        throw new Exception("Deletion affected shared content or left orphaned data");
    Console.WriteLine("PASS: confirmed project deletion, shared secrets, links and SOPS paths");
    manager.SelectProject(Guid.Empty);
    manager.DeleteProject(right.Id);
    if (manager.Files.Single() != file || manager.FindSecrets(null, "Temporary").Single() != loose)
        throw new Exception("Last membership deletion did not release objects");
    using (var coldFilter = new SecretManager(vaultPath))
        if (coldFilter.CurrentProject?.Id != Guid.Empty || coldFilter.Files.Single() != file || coldFilter.EntryIds.Length > 0)
            throw new Exception("Unassigned selection did not persist safely");
    manager.SelectProject(null);
    Console.WriteLine("PASS: unassigned entries, age, paths, sharing, persistent filter and export");
    manager.Lock();
    using (var probe = new Vault(vaultPath, "test passphrase", false))
    {
        probe.Suspend();
        if (probe.Library.Secrets.Length != 0 || probe.Library.Identities.Length != 0 || probe.Library.Files.Length != 0)
            throw new Exception("Suspension retained the decrypted library");
        try { probe.Restore("wrong password"); throw new Exception("Protected session accepted wrong master password"); }
        catch (CryptographicException) { }
        probe.Restore();
        if (probe.Library.Secrets.Single(s => s.Title.Id == saved.Id).Value != sample || probe.SopsKeys.Identities.Length != 1)
            throw new Exception("Protected session lost vault data");
    }
    var encrypted = Encoding.UTF8.GetString(File.ReadAllBytes(vaultPath));
    if (encrypted.Contains("visible note") || encrypted.Contains("hidden note") || encrypted.Contains(identity) || encrypted.Contains(file) || encrypted.Contains("Deploy token") || encrypted.Contains("Infra"))
        throw new Exception("Vault plaintext");
    try { using var wrong = new Vault(vaultPath, "wrong", false); throw new Exception("Wrong password accepted"); }
    catch (CryptographicException) { }
    manager.Unlock("test passphrase");
    if (manager.FindSecrets("infra", "DEPLOY").Single() != saved || manager.ReadValue(saved.Id) != sample ||
        manager.FindSecrets(null, "deploy").Length != 2 || manager.FindSecrets(null, "demo").Length != 0)
        throw new Exception("Secret search or round trip failed");
    if (manager.Details(account.Id).Note != "visible note" || manager.ReadValue(account.Id, SecretField.PrivateNote) != "hidden note" ||
        manager.ReadValue(ssh.Id, SecretField.Passphrase) != "phrase" || manager.Related(account.Id).Length != 2 ||
        !manager.Favorites.Contains(account.Id)) throw new Exception("Missing typed fields");
    var beforeNesting = File.ReadAllBytes(vaultPath);
    try
    {
        manager.SaveEntry(new ProjectSecret(new SecretTitle(Guid.Empty, "Work", "Nested"), "nested"), [ssh.Id]);
        throw new Exception("Nested child accepted");
    }
    catch (InvalidOperationException) { }
    if (!beforeNesting.SequenceEqual(File.ReadAllBytes(vaultPath))) throw new Exception("Invalid link wrote vault");
    var infra = manager.Projects.Single(p => p.Name == "Infra");
    var billing = manager.Projects.Single(p => p.Name == "Billing");
    var fullBackup = Path.Combine(root, "full.skopka");
    var limitedBackup = Path.Combine(root, "selected.skopka");
    var linkedBackup = Path.Combine(root, "linked.skopka");
    const string exportPassword = "independent export password";
    try { manager.Export(fullBackup, "test passphrase", null, false); throw new Exception("Master password reused"); }
    catch (InvalidOperationException) { }
    manager.Export(fullBackup, exportPassword, null, false);
    manager.Export(limitedBackup, exportPassword, [infra.Id, billing.Id], false);
    manager.Export(linkedBackup, exportPassword, [infra.Id], true);
    var archiveBytes = File.ReadAllBytes(fullBackup);
    if (Encoding.UTF8.GetString(archiveBytes).Contains(identity) || Encoding.UTF8.GetString(archiveBytes).Contains("Infra"))
        throw new Exception("Plaintext export");
    var limited = Vault.ReadExport(limitedBackup, exportPassword);
    var linked = Vault.ReadExport(linkedBackup, exportPassword);
    if (limited.Projects.Length != 2 || limited.Secrets.Length != 2 || limited.Links.Length != 0 ||
        linked.Projects.Single().Id != infra.Id || linked.Secrets.Length != 2 || linked.Links.Length != 1 ||
        !linked.Secrets.Any(e => e.Title.Id == ssh.Id) || linked.Secrets.Any(e => e.Title.Id == account.Id))
        throw new Exception("Incorrect export scope or recursive export");
    var special = manager.SaveEntry(new ProjectSecret(new SecretTitle(Guid.Empty, "Infra", "Ключ, \"А\""), "=test\n\n'пример, 🗝️\r\n")
        { Details = new SecretDetails { Note = "  text  ", Tags = "a, b", Expires = new DateOnly(2031, 1, 5) } }, []);
    var recoveryFile = Path.Combine(root, "damaged.sops.json");
    var backupFile = recoveryFile + ".bak";
    byte[] damagedBytes = [0xef, 0xbb, 0xbf, 10, 13];
    File.WriteAllBytes(recoveryFile, damagedBytes);
    File.WriteAllText(backupFile, "existing");
    try
    {
        StudioWindow.SaveRecovered(recoveryFile, backupFile, [1], damagedBytes, SHA256.HashData(damagedBytes));
        throw new Exception("Recovery overwrote a backup");
    }
    catch (IOException) { }
    if (!File.ReadAllBytes(recoveryFile).SequenceEqual(damagedBytes) || File.ReadAllText(backupFile) != "existing")
        throw new Exception("Failed recovery damaged original or backup");
    try
    {
        StudioWindow.SaveRecovered(recoveryFile, backupFile + ".new", [1], damagedBytes, SHA256.HashData([0]));
        throw new Exception("Recovery overwrote an external change");
    }
    catch (IOException) { }
    Console.WriteLine("PASS: backup collision and external change stop recovery");
    static Configuration Damage(Configuration original, string address)
    {
        var node = original.Root.Route(address)!.Last();
        var index = original.Text.IndexOf("data:", node.Start, node.End - node.Start, StringComparison.Ordinal) + 5;
        if (index < 5) throw new Exception("Missing fixture ciphertext");
        return new Configuration(original.Text[..index] + "!" + original.Text[(index + 1)..], syntax: original.Format);
    }
    var transferKey = manager.AgeKeys.Single(t => manager.ReadValue(t.Id) == identity);
    async Task TestRecovery(Configuration encrypted, string address)
    {
        var broken = Damage(encrypted, address);
        var field = broken.Root.Route(address)!.Last();
        var repaired = new Configuration(await manager.RecoverConfiguration(broken, transferKey.Id, field, "\"restored\""), syntax: broken.Format);
        var target = repaired.Root.Route(address)!.Last();
        if (!repaired.Encrypted(target) || repaired.Text.Contains("restored") ||
            await manager.ReadConfiguration(repaired, transferKey.Id, target) != "\"restored\"")
            throw new Exception("Recovery verification failed");
        var expectedPlain = await manager.ReadConfiguration(encrypted, transferKey.Id);
        var repairedPlain = await manager.ReadConfiguration(repaired, transferKey.Id);
        if (expectedPlain.Replace("before", "restored") != repairedPlain) throw new Exception("Recovery changed siblings");
        Console.WriteLine("PASS: recovery without clean copy " + broken.Format);
    }
    async Task TestCiphertextActions(Configuration original, string path)
    {
        var current = original;
        foreach (var action in new[] { SourceAction.Compact, SourceAction.Format, SourceAction.DecodeUnicode })
        {
            if (!current.Supports(action)) continue;
            current = new Configuration(current.Transform(action), syntax: original.Format);
            var secretField = current.Root.Route(path)!.Last();
            if (!current.Sealed || current.Text.Contains("before") || !current.Encrypted(secretField) ||
                !current.Text.Contains(original.Raw(original.Root.Route(path)!.Last()).Trim('"', '\'')) ||
                await manager.ReadConfiguration(current, transferKey.Id, secretField) != "\"before\"")
                throw new Exception("SOPS formatting " + current.Format + " " + action);
            await manager.ReadConfiguration(current, transferKey.Id);
        }
        Console.WriteLine("PASS: ciphertext-only formatting and SOPS MAC verification " + original.Format);
    }
    var commented = new Configuration(await manager.ProtectConfiguration(new Configuration(
        "# top-note\ndb:\n  token: test # inline-note\n  # next-note\n  user: name\n"), transferKey.Id, []));
    var expectedComments = await manager.ReadConfiguration(commented, transferKey.Id);
    foreach (var action in new[] { SourceAction.Format, SourceAction.Compact, SourceAction.Format })
    {
        commented = new Configuration(commented.Transform(action), syntax: "YAML");
        var clear = await manager.ReadConfiguration(commented, transferKey.Id);
        if (clear != expectedComments || !new[] { "top-note", "inline-note", "next-note" }.All(note =>
                !commented.Text.Contains(note) && clear.Contains(note)) || clear.Contains("ENC["))
            throw new Exception("Encrypted YAML comment lost after " + action);
    }
    Console.WriteLine("PASS: SOPS encrypted standalone and inline YAML comments decrypt after formatting");
    static void CheckSourceEdit(Configuration doc, JsonItem target, Dictionary<JsonItem, string> values)
    {
        var edit = new SourceValueEdit(doc, target, values);
        var replacement = doc.Text[..edit.Start] + "ENC[test]" + doc.Text[edit.End(doc.Text.Length)..];
        if (!edit.Accepts(replacement) || edit.Accepts(" " + replacement) || edit.Accepts(replacement + " ") ||
            !doc.Text[edit.Start..edit.End(doc.Text.Length)].StartsWith("ENC["))
            throw new Exception("Invalid ciphertext edit range in " + doc.Format);
        var parsed = new Configuration(replacement, syntax: doc.Format);
        var retained = edit.Rebind(parsed);
        if (retained.Count != values.Count - 1 || retained.Values.Contains("before") ||
            !parsed.SourcePreviews(retained).OrderBy(p => p.Start).SequenceEqual(edit.Previews(replacement.Length).OrderBy(p => p.Start)))
            throw new Exception("Stale ciphertext preview in " + doc.Format);
    }
    foreach (var sampleConfig in new[] { "{\"db\":{\"host\":\"local\",\"password\":\"before\"},\"items\":[1,2]}",
        "db:\n  host: local\n  password: before\nitems: [1, 2]\n" })
    {
        var config = new Configuration(sampleConfig);
        var encryptedConfig = new Configuration(await manager.ProtectConfiguration(config, transferKey.Id, ["$.db.host"]));
        var hostField = encryptedConfig.Root.Route("db.host")!.Last();
        var pwField = encryptedConfig.Root.Route("db.password")!.Last();
        await TestCiphertextActions(encryptedConfig, "db.password");
        await TestRecovery(encryptedConfig, "db.password");
        var twice = Damage(Damage(encryptedConfig, "db.password"), "items.0");
        var treeValues = await manager.ReadPreviewValues(encryptedConfig, transferKey.Id);
        CheckSourceEdit(encryptedConfig, pwField, treeValues);
        if (treeValues.ContainsKey(hostField) || treeValues[pwField] != "before" ||
            treeValues[encryptedConfig.Root.Route("items.1")!.Last()] != "2" ||
            encryptedConfig.Display(pwField) != "••••••••")
            throw new Exception("SOPS tree preview leaked into the source or lost a nested value");
        var previews = encryptedConfig.SourcePreviews(treeValues);
        if (!previews.Contains(new SourcePreview(pwField.Start, pwField.End, "\"before\"")) ||
            previews.Any(v => !encryptedConfig.Text[v.Start..v.End].Contains("ENC[")) ||
            !previews.Any(v => v.Text == "2"))
            throw new Exception("Source preview lost the encrypted range or value type");
        try
        {
            await manager.ReadPreviewValues(twice, transferKey.Id);
            throw new Exception("Damaged SOPS tree revealed");
        }
        catch (InvalidOperationException) { }
        try
        {
            await manager.RecoverConfiguration(twice, transferKey.Id, twice.Root.Route("db.password")!.Last(), "\"wrong\"");
            throw new Exception("Second broken value accepted");
        }
        catch (InvalidOperationException) { }
        if (encryptedConfig.Encrypted(hostField) || !encryptedConfig.Encrypted(pwField) ||
            await manager.ReadConfiguration(encryptedConfig, transferKey.Id, pwField) != "\"before\"")
            throw new Exception("Mixed SOPS fields");
        var renamed = await manager.ChangeConfigurationNode(encryptedConfig, transferKey.Id,
            encryptedConfig.Root.Route("db")!.Last(), "store", null, DropAt.Inside, ["$.db.host"]);
        var renamedFile = new Configuration(renamed.Text, syntax: config.Format);
        if (renamedFile.Encrypted(renamedFile.Root.Route("store.host")!.Last()) ||
            !renamedFile.Encrypted(renamedFile.Root.Route("store.password")!.Last()) ||
            await manager.ReadConfiguration(renamedFile, transferKey.Id, renamedFile.Root.Route("store.password")!.Last()) != "\"before\"")
            throw new Exception("SOPS rename and protection mapping");
        var cloned = await manager.ChangeConfigurationNode(encryptedConfig, transferKey.Id,
            encryptedConfig.Root.Route("db")!.Last(), null, null, DropAt.Inside, ["$.db.host"], new(NodeCommand.Duplicate, "replica"));
        var clonedDoc = new Configuration(cloned.Text, syntax: config.Format);
        if (clonedDoc.Encrypted(clonedDoc.Root.Route("replica.host")!.Last()) ||
            !clonedDoc.Encrypted(clonedDoc.Root.Route("replica.password")!.Last()) || cloned.Text.Contains("before"))
            throw new Exception("SOPS duplicate protection");
        var editedConfig = new Configuration(await manager.EditConfiguration(encryptedConfig, transferKey.Id, pwField, "\"after\""));
        if (await manager.ReadConfiguration(editedConfig, transferKey.Id, editedConfig.Root.Route("db.password")!.Last()) != "\"after\"")
            throw new Exception("SOPS field edit");
        var editedHost = new Configuration(await manager.EditConfiguration(editedConfig, transferKey.Id,
            editedConfig.Root.Route("db.host")!.Last(), editedConfig.EncodeField(editedConfig.Root.Route("db.host")!.Last(), "other")));
        if (editedHost.Encrypted(editedHost.Root.Route("db.host")!.Last()) || !editedHost.Text.Contains("other"))
            throw new Exception("Cleartext host edit");
        var openHost = editedHost.Root.Route("db.host")!.Last();
        var withNull = new Configuration(await manager.EditConfiguration(editedHost, transferKey.Id, openHost,
            editedHost.EncodeField(openHost, "null", NodeType.Null)), syntax: config.Format);
        var decoded = new Configuration(await manager.ReadConfiguration(withNull, transferKey.Id), syntax: config.Format);
        if (decoded.FieldType(decoded.Root.Route("db.host")!.Last()) != NodeType.Null ||
            !withNull.Encrypted(withNull.Root.Route("db.password")!.Last()) || encryptedConfig.AllowsNull(pwField))
            throw new Exception("SOPS null or sibling protection");
        var sealedAll = new Configuration(await manager.ProtectConfiguration(editedConfig, transferKey.Id, []));
        if (!sealedAll.Encrypted(sealedAll.Root.Route("db.host")!.Last())) throw new Exception("SOPS branch rules");
        Console.WriteLine("PASS: mixed configuration " + config.Format);
    }
    try { new Configuration("{\"left\":{\"x\":1,\"other\":3},\"right\":{\"x\":2}}").OpenPattern(["$.left.x"]); throw new Exception("Unsafe regex"); }
    catch (InvalidDataException) { }
    var converted = new Configuration("{db:{port:5432, key:'abc'},flags:[true,false]}");
    if (!converted.ConvertTo(".env").Contains("db__port=5432") ||
        !converted.ConvertTo("INI").Contains("[db]") ||
        !new Configuration(converted.ConvertTo("YAML"), syntax: "YAML").ConvertTo("JSON").Contains("5432"))
        throw new Exception("JSON5 conversion");
    try { new Configuration("{a__b:1,a:{b:2}}").ConvertTo(".env"); throw new Exception("Collision allowed"); }
    catch (InvalidDataException) { }
    var envText = new Configuration("# note\nexport HOST='a # b'\nKEY=\"line1\nline2\"\nEMPTY=");
    if (envText.Format != ".env" || JsonDocument.Parse(envText.ConvertTo("JSON")).RootElement.GetProperty("KEY").GetString() != "line1\nline2")
        throw new Exception("dotenv multiline parse");
    foreach (var exampleText in new[] { "host=local\r\npassword=before\r\n", "user=test\n[db]\nhost=local\npassword=before\n" })
    {
        var config = new Configuration(exampleText);
        var prefix = config.Format == "INI" ? "db." : "";
        var text = await manager.ProtectConfiguration(config, transferKey.Id, ["$." + prefix + "host"]);
        var enc = new Configuration(text);
        var pw = enc.Root.Route(prefix + "password")!.Last();
        var flatPreview = await manager.ReadPreviewValues(enc, transferKey.Id);
        CheckSourceEdit(enc, pw, flatPreview);
        if (flatPreview[pw] != "before" || flatPreview.ContainsKey(enc.Root.Route(prefix + "host")!.Last()) ||
            !enc.SourcePreviews(flatPreview).Contains(new SourcePreview(pw.Start, pw.End, "before")))
            throw new Exception("Flat SOPS tree preview");
        await TestCiphertextActions(enc, prefix + "password");
        await TestRecovery(enc, prefix + "password");
        if (!enc.Sealed || enc.Format != config.Format || enc.Encrypted(enc.Root.Route(prefix + "host")!.Last()) ||
            !enc.Encrypted(pw) || await manager.ReadConfiguration(enc, transferKey.Id, pw) != "\"before\"")
            throw new Exception("Flat SOPS read");
        var edited = new Configuration(await manager.EditConfiguration(enc, transferKey.Id, pw, "\"after\""));
        if (await manager.ReadConfiguration(edited, transferKey.Id, edited.Root.Route(prefix + "password")!.Last()) != "\"after\"")
            throw new Exception("Flat SOPS edit");
        var jsonConfig = new Configuration(await manager.ConvertConfiguration(edited,"JSON",transferKey.Id));
        if (!jsonConfig.Sealed || jsonConfig.Text.Contains("after") ||
            !jsonConfig.Encrypted(jsonConfig.Root.Route(prefix + "host")!.Last())) throw new Exception("Encrypted conversion");
        Console.WriteLine("PASS: configuration " + config.Format + " with mixed SOPS, edit, encrypted conversion");
    }
    var simpleConfig = new Configuration("{\"USER\":\"alice\",\"API_KEY\":\"a=b#c\"}");
    foreach (var from in Configuration.Formats)
    {
        var parsed = new Configuration(simpleConfig.ConvertTo(from), syntax: from);
        foreach (var to in Configuration.Formats)
        {
            var after = new Configuration(parsed.ConvertTo(to), syntax: to);
            if (JsonDocument.Parse(after.ConvertTo("JSON")).RootElement.GetProperty("API_KEY").GetString() != "a=b#c")
                throw new Exception($"Conversion changed data: {from} -> {to}");
        }
    }
    foreach (var to in new[] { ".env", "INI" })
    {
        var sealedConfig = new Configuration(await manager.ConvertConfiguration(simpleConfig, to, transferKey.Id), syntax: to);
        if (!sealedConfig.Sealed || sealedConfig.Text.Contains("a=b#c")) throw new Exception("Conversion left cleartext");
        var restored = new Configuration(await manager.ConvertConfiguration(sealedConfig, "YAML", transferKey.Id), syntax: "YAML");
        if (!restored.Sealed || (await manager.ReadConfiguration(restored, transferKey.Id, restored.Root.Route("API_KEY")!.Last())) != "\"a=b#c\"")
            throw new Exception("Encrypted roundtrip");
    }
    Console.WriteLine("PASS: format conversion matrix, encrypted dotenv/INI to YAML");
    var sopsPath = Path.Combine(root, "export.sops.json");
    await manager.WriteSopsTransfer(sopsPath, transferKey.Id, null, false, null);
    if (SecretManager.TransferHeader(sopsPath) != "sops" || SecretManager.TransferHeader(file) != "sops" ||
        File.ReadAllText(sopsPath).Contains(identity) ||
        (await manager.ReadSopsTransfer(sopsPath)).Secrets.Single(e => e.Title.Id == special.Id).Value != manager.ReadValue(special.Id) ||
        (await manager.ReadSopsTransfer(file)).Secrets.Single(e => e.Title.Name == "app.tokens.0").Value != "before")
        throw new Exception("SOPS transfer failed");
    Console.WriteLine("PASS: transfer SOPS JSON and YAML");
    foreach (var suffix in new[] { "env", "zip" })
    {
        var envFile = Path.Combine(root, "sample." + suffix);
        var pw = suffix == "zip" ? "env sample pass" : null;
        manager.WriteTransfer(envFile, TransferFormat.Env, pw, null, false, false, special.Id);
        var env = manager.ReadTransfer(envFile, pw);
        if (env.Format != TransferFormat.Env || env.Archive.Secrets.Single().Value != manager.ReadValue(special.Id))
            throw new Exception("dotenv roundtrip");
    }
    var rawEnv = TransferFormats.Decode("export NAME='a#b'\nAPI_KEY=\"a\\n$HOME\" # test\n"u8.ToArray());
    if (rawEnv.Entries[0].Value != "a#b" || rawEnv.Entries[1].Value != "a\n$HOME") throw new Exception("dotenv read");
    Console.WriteLine("PASS: transfer dotenv and zipped dotenv");
    foreach (var format in Enum.GetValues<TransferFormat>().Except([TransferFormat.Env, TransferFormat.Sops]))
    {
        foreach (bool protect in format is TransferFormat.Studio or TransferFormat.KeePass ? new[] { true } : new[] { false, true })
        {
            var pass = protect ? "sample archive 123" : null;
            var dest = Path.Combine(root, $"{format}-{protect}." + (protect && format is not (TransferFormat.Studio or TransferFormat.KeePass) ? "zip" : format.Extension()));
            manager.WriteTransfer(dest, format, pass, null, false, false, null);
            if (protect && Encoding.UTF8.GetString(File.ReadAllBytes(dest)).Contains(identity)) throw new Exception("Leaked key");
            if (format == TransferFormat.KeePass)
            {
                try { manager.ReadTransfer(dest, "bad-password"); throw new Exception("Wrong KDBX password accepted"); }
                catch (InvalidDataException) { }
            }
            var (detected, unpacked) = manager.ReadTransfer(dest, pass);
            if (detected != format || unpacked.Secrets.Length != manager.AllTitles.Length ||
                unpacked.Secrets.Single(e => e.Title.Id == special.Id).Value != manager.ReadValue(special.Id) ||
                unpacked.Secrets.Single(e => e.Title.Id == account.Id).PrivateNote != "hidden note" ||
                unpacked.Secrets.Single(e => e.Title.Id == ssh.Id).Passphrase != "phrase" ||
                !unpacked.Secrets.Any(e => e.Value == identity) || unpacked.Secrets.Any(e => e.History.Length > 0))
                throw new Exception("Transfer mismatch: " + format);
            if (manager.Import(unpacked, false, preview: true).Imported != 0) throw new Exception("Preview conflict");
            if (protect && format is not (TransferFormat.Studio or TransferFormat.KeePass))
            {
                try { manager.ReadTransfer(dest, "bad-password"); throw new Exception("Wrong ZIP password accepted"); }
                catch (InvalidDataException) { }
                if (OperatingSystem.IsWindows() && File.Exists(@"C:\Program Files\7-Zip\7z.exe"))
                    Run(@"C:\Program Files\7-Zip\7z.exe", ["t", "-p" + pass, dest]);
            }
        }
        Console.WriteLine("PASS: transfer " + format);
    }
    var zipBytes = TransferZip.Pack("test-value"u8.ToArray(), "json", "тестовый password 123");
    if (!TransferZip.Unpack(zipBytes, "тестовый password 123").SequenceEqual("test-value"u8.ToArray()))
        throw new Exception("Unicode ZIP password");
    var descriptor = zipBytes.AsSpan().LastIndexOf("PK\x07\x08"u8);
    zipBytes[descriptor - 1] ^= 1;
    try { TransferZip.Unpack(zipBytes, "тестовый password 123"); throw new Exception("ZIP authentication failure"); }
    catch (InvalidDataException) { }
    var singleExport = Path.Combine(root, "single.skopka");
    manager.WriteTransfer(singleExport, TransferFormat.Studio, exportPassword, null, false, false, special.Id);
    var single = Vault.ReadExport(singleExport, exportPassword);
    if (single.Secrets.Single().Title.Id != special.Id || single.Files.Length != 0 || single.Links.Length != 0)
        throw new Exception("Single export scope");
    manager.DeleteEntry(special.Id);
    var targetPath = Path.Combine(root, "target", "vault.bin");
    using (var target = new SecretManager(targetPath))
    {
        target.Create("new local master");
        target.EnablePin("0042");
        target.SetUsePinForSecrets(true);
        var local = target.AddSecret("Local", "Only here", "local value");
        var before = File.ReadAllBytes(targetPath);
        try { target.Import(fullBackup, "bad password", true); throw new Exception("Wrong archive password accepted"); }
        catch (InvalidDataException) { }
        archiveBytes[^1] ^= 1;
        var damaged = Path.Combine(root, "damaged.skopka");
        File.WriteAllBytes(damaged, archiveBytes);
        try { target.Import(damaged, exportPassword, true); throw new Exception("Tampered archive accepted"); }
        catch (InvalidDataException) { }
        if (!before.SequenceEqual(File.ReadAllBytes(targetPath))) throw new Exception("Rejected import changed vault");
        var merged = target.Import(linkedBackup, exportPassword, false);
        if (merged.Imported != 2 || target.ReadValue(local.Id) != "local value" ||
            target.Import(linkedBackup, exportPassword, false).Imported != 0) throw new Exception("Merge failed");
        target.SaveEntry(new ProjectSecret(saved, "local edit"), target.Related(saved.Id));
        target.Import(fullBackup, exportPassword, false);
        if (target.ReadValue(saved.Id) != "local edit") throw new Exception("Merge overwrote local value");
        target.Import(fullBackup, exportPassword, true);
        target.Lock();
        target.Unlock("new local master");
        if (!target.UsePinForSecrets || target.ReadValue(saved.Id) != sample || target.KeyCount != 1 ||
            target.AllTitles.Any(t => t.Id == local.Id) || target.Related(ssh.Id).Length != 2 ||
            target.ReadValue(ssh.Id, SecretField.Passphrase) != "phrase" || !target.Projects.Any(p => p.Name == "Local"))
            throw new Exception("Replacement changed credentials, catalog or links");
    }
    using (var rekey = new SecretManager(targetPath))
    {
        const string firstPassword = "new local master";
        const string secondPassword = "changed test password";
        var before = File.ReadAllBytes(targetPath);
        try { rekey.ChangeMasterPassword("wrong password", secondPassword); throw new Exception("Incorrect password accepted"); }
        catch (CryptographicException) { }
        if (!before.SequenceEqual(File.ReadAllBytes(targetPath))) throw new Exception("Failed change altered vault");
        rekey.ChangeMasterPassword(firstPassword, secondPassword);
        if (rekey.IsOpen || before.AsSpan(8, 16).SequenceEqual(File.ReadAllBytes(targetPath).AsSpan(8, 16)))
            throw new Exception("Locked change failed to rotate salt");
        try { rekey.Unlock(firstPassword); throw new Exception("Previous password accepted"); }
        catch (CryptographicException) { }
        rekey.Unlock(secondPassword);
        if (rekey.ReadValue(saved.Id) != sample || !rekey.UsePinForSecrets || rekey.Related(ssh.Id).Length != 2)
            throw new Exception("Rekey lost data or PIN");
        rekey.LockScreen();
        rekey.ChangeMasterPassword(secondPassword, firstPassword);
        if (rekey.Resume("0042")) throw new Exception("Old suspended key retained");
        rekey.Unlock(firstPassword);
        rekey.ChangeMasterPassword(firstPassword, secondPassword);
        rekey.AddSecret("Work", "After rekey", "persisted");
        rekey.LockScreen();
        if (!rekey.Resume("0042") || rekey.ReadValue(saved.Id) != sample) throw new Exception("PIN resume after change failed");
        rekey.Lock();
        rekey.Unlock(secondPassword);
        if (rekey.FindSecrets("Work", "After rekey").Length != 1) throw new Exception("Post-change save lost");
        Console.WriteLine("PASS: master password rotation while open, locked and suspended");
    }
    Console.WriteLine("PASS: export scopes, one-level links, wrong password, tampering, merge, repeat and replace");
    manager.DeleteEntry(account.Id);
    if (manager.Related(ssh.Id).Single() != saved.Id || manager.Related(note.Id).Length != 0 ||
        manager.ReadValue(note.Id) != "line1\nline2") throw new Exception("Related entry lost");
    Console.WriteLine("PASS: typed secrets, notes, shared keys and migration");
    var shared = manager.SaveProject(new StudioProject(Guid.Empty, "Shared", "Two teams", "#5595E8")
        { Entries = [ssh.Id] });
    manager.SelectProject(shared.Id);
    if (manager.Files.Count != 0 || manager.KeyCount != 0 || manager.FindSecrets(null, "").Single() != ssh)
        throw new Exception("Global project filter failed");
    await manager.ImportKeys(keyFile);
    manager.OpenFile(file);
    if (manager.Files.Single() != file || manager.KeyCount != 1) throw new Exception("Project import failed");
    manager.SaveProject(manager.CurrentProject! with { Name = "Renamed" });
    manager.Lock();
    manager.Unlock("test passphrase");
    if (manager.CurrentProject?.Id != shared.Id || manager.KeyCount != 1) throw new Exception("Project selection or shared key lost");
    manager.SelectProject(shared.Id);
    if (manager.CurrentProject?.Name != "Renamed" || manager.CurrentProject.Description != "Two teams" ||
        manager.CurrentProject.Color != "#5595E8") throw new Exception("Project edit lost");
    Console.WriteLine("PASS: project migration, sharing, filters and scoped SOPS");
    var doc = manager.OpenFile(manager.Files.Single());
    var app = doc.Roots.Single();
    var token = app.Children[0].Children.Single();
    var port = app.Children[1];
    var selectedAgeKey = manager.AgeKeys.Single().Id;
    var fileScope = manager.SaveProject(new StudioProject(Guid.Empty, "Config scope"));
    try { manager.ConfigureFile(file, fileScope.Id, "YAML", selectedAgeKey); throw new Exception("Cross-project key accepted"); }
    catch (InvalidOperationException) { }
    manager.ConfigureFile(file, shared.Id, "YAML", selectedAgeKey, displayName: "  Alias  ");
    manager.ConfigureFile(file, shared.Id, "YAML", selectedAgeKey);
    if (new ProjectStore(vaultPath).Attachment(file)?.DisplayName != "Alias")
        throw new Exception("File display name was not persisted");
    if (File.ReadAllText(catalogPath).Contains(selectedAgeKey.ToString())) throw new Exception("Public file key ID");
    manager.Lock();
    if (manager.ConfigurationKey(file) != Guid.Empty) throw new Exception("Locked file key");
    manager.Unlock("test passphrase");
    if (manager.ConfigurationKey(file) != selectedAgeKey || manager.Attachment(file)?.Syntax != "YAML")
        throw new Exception("Missing attached file settings");
    manager.ConfigureFile(file, fileScope.Id, "JSON", Guid.Empty);
    if (manager.ConfigurationKey(file) != Guid.Empty || manager.FileOwner(file)?.Id != fileScope.Id || manager.Files.Count != 0)
        throw new Exception("Reassignment leaked previous key");
    manager.ConfigureFile(file, Guid.Empty, null, Guid.Empty);
    if (manager.Attachment(file) != null) throw new Exception("Unattached settings");
    manager.ConfigureFile(file, shared.Id, "YAML", selectedAgeKey);
    manager.DeleteProject(fileScope.Id);
    Console.WriteLine("PASS: scoped recent files, unique attachment, encrypted project key and detach");
    var wrongKey = manager.SaveEntry(new ProjectSecret(new SecretTitle(Guid.Empty, "Renamed", "Other age", SecretKind.Age),
        agePair.Private) { Details = new SecretDetails { PublicKey = agePair.Public } }, []);
    if (!doc.AgeRecipients.Contains(recipient) || manager.KeyCount != 2) throw new Exception("Missing recipient or key");
    var wrongSource = Damage(new Configuration(File.ReadAllText(file)), "app.tokens.0");
    try
    {
        await manager.RecoverConfiguration(wrongSource, wrongKey.Id, wrongSource.Root.Route("app.tokens.0")!.Last(), "\"new\"");
        throw new Exception("Wrong recovery key accepted");
    }
    catch (InvalidDataException) { }
    Console.WriteLine("PASS: incorrect recovery key rejected");
    try { manager.OpenFile(file, wrongKey.Id); throw new Exception("Wrong age recipient"); }
    catch (InvalidDataException) { }
    try { await manager.Reveal(doc, token, wrongKey.Id); throw new Exception("Other vault keys passed to SOPS"); }
    catch (InvalidOperationException) { }
    manager.DeleteEntry(wrongKey.Id);
    using (var cleanup = new SecretManager(Path.Combine(root, "cleanup", "vault.bin")))
    {
        cleanup.Create("cleanup test master");
        var owner = cleanup.SaveProject(new StudioProject(Guid.Empty, "Files"));
        var otherScope = cleanup.SaveProject(new StudioProject(Guid.Empty, "Other"));
        var cleanupFile = Path.Combine(root, "cleanup", "example.yaml");
        File.WriteAllText(cleanupFile, "demo: temporary");
        foreach (var action in new[] { "keep", "detach", "erase" })
        {
            cleanup.SelectProject(null);
            var fixture = cleanup.SaveEntry(new ProjectSecret(new SecretTitle(Guid.Empty, "Files", "age", SecretKind.Age),
                agePair.Private) { Details = new SecretDetails { PublicKey = agePair.Public } }, []);
            cleanup.ConfigureFile(cleanupFile, owner.Id, "YAML", fixture.Id);
            cleanup.RememberConfiguration(cleanupFile);
            cleanup.SelectProject(otherScope.Id);
            if (cleanup.AttachedFiles(fixture.Id).Single() != cleanupFile || cleanup.Attachment(cleanupFile)?.Sops != true)
                throw new Exception("Key references across projects");
            try { cleanup.DeleteEntry(fixture.Id, false, [cleanupFile]); throw new Exception("Erase without detach"); }
            catch (InvalidOperationException) { }
            var failures = cleanup.DeleteEntry(fixture.Id, action != "keep", action == "erase" ? [cleanupFile] : []);
            cleanup.SelectProject(null);
            cleanup.Lock();
            cleanup.Unlock("cleanup test master");
            if (failures.Length != 0 || cleanup.ConfigurationKey(cleanupFile) != Guid.Empty ||
                (action == "keep" ? cleanup.Attachment(cleanupFile) is not { Sops: false, Syntax: "YAML" } : cleanup.Attachment(cleanupFile) != null) ||
                (action == "erase" ? File.Exists(cleanupFile) || cleanup.RecentFiles.Contains(cleanupFile) : File.ReadAllText(cleanupFile) != "demo: temporary"))
                throw new Exception("Unexpected file cleanup: " + action);
        }
        Console.WriteLine("PASS: key removal, SOPS reset, detach, confirmed disk deletion");
    }
    try { await manager.Reveal(doc, token, ssh.Id); throw new Exception("Invalid key accepted"); }
    catch (InvalidOperationException) { }
    if (JsonSerializer.Deserialize<string>(await manager.Reveal(doc, token, selectedAgeKey)) != "before")
        throw new Exception("Reveal failed");
    await manager.Save(doc, token, "\"after\"", selectedAgeKey);
    await manager.Save(doc, port, "443", selectedAgeKey);
    using var json = JsonDocument.Parse(Run("sops", ["decrypt", "--output-type", "json", file], key: identity));
    var values = json.RootElement.GetProperty("app");
    if (values.GetProperty("tokens")[0].GetString() != "after" || values.GetProperty("port").GetInt32() != 443)
        throw new Exception("Round trip failed");
    File.AppendAllText(file, "\n");
    try { await manager.Save(doc, port, "81", selectedAgeKey); throw new Exception("External edit lost"); }
    catch (IOException) { }
    manager.DeleteProject(shared.Id);
    if (manager.CurrentProject != null || manager.ReadValue(ssh.Id) != "private key" ||
        manager.Files.Single() != file || manager.KeyCount != 1) throw new Exception("Project deletion lost data");
    manager.Lock();
    var preserved = manager.SaveProject(new StudioProject(Guid.Empty, "Preserved") { Files = [file] });
    manager.SelectProject(preserved.Id);
    var publicBeforeReset = File.ReadAllBytes(catalogPath);
    manager.Create("replacement passphrase", replace: true);
    if (!publicBeforeReset.SequenceEqual(File.ReadAllBytes(catalogPath)) || manager.CurrentProject?.Id != preserved.Id ||
        manager.Files.Single() != file) throw new Exception("Reset changed public projects");
    manager.SelectProject(null);
    manager.Lock();
    try { manager.Unlock("test passphrase"); throw new Exception("Old password accepted"); }
    catch (CryptographicException) { }
    manager.Unlock("replacement passphrase");
    if (!manager.HasPin || manager.UsePinForSecrets || manager.Files.Single() != file || manager.KeyCount != 0 || manager.FindSecrets(null, "").Length != 0)
        throw new Exception("Replacement not empty");
    Console.WriteLine("PASS: persistent PIN, password-first restart, attempt limit, legacy vault, personal secrets and SOPS");
}
finally { Directory.Delete(root, true); }

static string Run(string name, string[] args, string input = "", string key = "")
{
    var start = new ProcessStartInfo(name) { UseShellExecute = false, RedirectStandardInput = true,
        RedirectStandardOutput = true, RedirectStandardError = true, StandardInputEncoding = new UTF8Encoding(false) };
    foreach (var arg in args) start.ArgumentList.Add(arg);
    if (name == "age")
    {
        start.Environment["AGE_PASSPHRASE"] = "test-only";
        start.Environment["AGE_PASSPHRASE_WORK_FACTOR"] = "12";
    }
    if (key.Length > 0) start.Environment["SOPS_AGE_KEY"] = key;
    using var process = Process.Start(start)!;
    process.StandardInput.Write(input); process.StandardInput.Close();
    var output = process.StandardOutput.ReadToEnd();
    process.WaitForExit();
    return process.ExitCode == 0 ? output : throw new Exception($"{name} exited with {process.ExitCode}");
}

static async Task CheckAgent(string folder)
{
    var provider = new LocalAgent();
    var key = SecretGenerator.Ssh("Ed25519");
    var blob = Convert.FromBase64String(key.Public.Split(' ')[1]);
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
    async Task Reply(Stream stream)
    {
        byte[] request = new byte[5];
        await stream.ReadExactlyAsync(request, timeout.Token);
        if (!request.SequenceEqual(new byte[] { 0, 0, 0, 1, 11 })) throw new Exception("Unexpected agent operation");
        using var buffer = new MemoryStream();
        void Number(int n)
        {
            Span<byte> field = stackalloc byte[4];
            System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(field, n);
            buffer.Write(field);
        }
        Number(13 + blob.Length + 4);
        buffer.WriteByte(12);
        Number(1);
        Number(blob.Length);
        buffer.Write(blob);
        Number(4);
        buffer.Write("test"u8);
        await stream.WriteAsync(buffer.ToArray(), timeout.Token);
    }
    void ReadOnly(AgentSnapshot result)
    {
        if (result.CanAdd || result.Keys.Single().PublicKey != key.Public || result.Keys.Single().Comment != "test")
            throw new Exception("Incorrect agent identities or permissions");
    }
    try { LocalAgent.ParseIdentities([12, 0, 0, 0, 1, 255, 255, 255, 255]); throw new Exception("Malformed agent response"); }
    catch (InvalidDataException) { }
    if (OperatingSystem.IsWindows())
    {
        string name = "studio-test-" + Guid.NewGuid().ToString("N");
        using var pipe = new System.IO.Pipes.NamedPipeServerStream(name, System.IO.Pipes.PipeDirection.InOut, 1,
            System.IO.Pipes.PipeTransmissionMode.Byte, System.IO.Pipes.PipeOptions.Asynchronous);
        var wait = pipe.WaitForConnectionAsync(timeout.Token);
        var list = provider.List(new AgentSelection(AgentMode.Custom, @"\\.\pipe\" + name));
        await wait;
        await Reply(pipe);
        ReadOnly(await list);
        Console.WriteLine("PASS: named pipe, read-only agent protocol, malformed reply");
        return;
    }
    var previous = Environment.GetEnvironmentVariable("SSH_AUTH_SOCK");
    try
    {
        var path = Path.Combine(folder, ".bitwarden-ssh-agent.sock");
        using var listener = new System.Net.Sockets.Socket(System.Net.Sockets.AddressFamily.Unix,
            System.Net.Sockets.SocketType.Stream, System.Net.Sockets.ProtocolType.Unspecified);
        listener.Bind(new System.Net.Sockets.UnixDomainSocketEndPoint(path));
        listener.Listen(2);
        Environment.SetEnvironmentVariable("SSH_AUTH_SOCK", path);
        foreach (var mode in new[] { AgentMode.Auto, AgentMode.Bitwarden })
        {
            var list = provider.List(new AgentSelection(mode));
            using var stream = new System.Net.Sockets.NetworkStream(await listener.AcceptAsync(timeout.Token), true);
            await Reply(stream);
            var result = await list;
            ReadOnly(result);
            if (result.Provider != AgentMode.Bitwarden) throw new Exception("Bitwarden socket not detected");
        }
        Console.WriteLine("PASS: Unix Bitwarden-compatible socket, automatic and explicit, read-only");
        if (!File.Exists("/usr/bin/ssh-agent")) return;
        var endpoint = Path.Combine(folder, "disposable.sock");
        var start = new ProcessStartInfo("/usr/bin/ssh-agent") { ArgumentList = { "-D", "-a", endpoint },
            RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        using var process = Process.Start(start)!;
        try
        {
            for (int i = 0; i < 100 && !File.Exists(endpoint); i++) await Task.Delay(20);
            if (!File.Exists(endpoint)) throw new Exception("Disposable ssh-agent unavailable");
            Environment.SetEnvironmentVariable("SSH_AUTH_SOCK", endpoint);
            var active = await provider.List(new AgentSelection());
            if (OperatingSystem.IsLinux() && !active.CanAdd)
            {
                if (active.Provider != AgentMode.Custom || active.Endpoint != endpoint) throw new Exception("Unverified peer");
                Console.WriteLine("PASS: OpenSSH without readable /proc executable is read-only");
                return;
            }
            if (!active.CanAdd || active.Provider != AgentMode.OpenSsh || active.Keys.Length != 0 ||
                active.Endpoint != endpoint) throw new Exception("Local OpenSSH detection failed");
            await provider.Add(active, key.Private);
            var confirmed = await provider.List(new AgentSelection(AgentMode.OpenSsh));
            if (confirmed.Keys.Single().PublicKey != key.Public) throw new Exception("Agent key mismatch");
            var readOnly = await provider.List(new AgentSelection(AgentMode.Custom, endpoint));
            if (readOnly.CanAdd) throw new Exception("Custom socket must be read only");
            Console.WriteLine("PASS: isolated OpenSSH agent detection, add, compare and custom endpoint");
        }
        finally { if (!process.HasExited) process.Kill(); await process.WaitForExitAsync(); }
    }
    finally { Environment.SetEnvironmentVariable("SSH_AUTH_SOCK", previous); }
}

internal sealed class DownloadStub(byte[] bytes, string location = "https://release-assets.githubusercontent.com/sample") : HttpMessageHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
    {
        if (request.RequestUri.Host == "github.com")
            return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.Found) { Headers = { Location = new Uri(location) } });
        if (request.RequestUri.Host != "release-assets.githubusercontent.com") throw new Exception("Unexpected host");
        return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) });
    }
}

internal sealed class ReleaseStub(int code, string tag) : HttpMessageHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
    {
        if (request.RequestUri?.AbsoluteUri != "https://api.github.com/repos/skopka/studio/releases/latest" ||
            request.Headers.Authorization != null || request.Content != null || request.Method != HttpMethod.Get)
            throw new Exception("Unexpected release request");
        return Task.FromResult(new HttpResponseMessage((System.Net.HttpStatusCode)code)
        {
            Content = new StringContent(JsonSerializer.Serialize(new { tag_name = tag, draft = false, prerelease = false }))
        });
    }
}
