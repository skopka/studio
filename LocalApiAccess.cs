using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Avalonia.Controls;
using Avalonia.Threading;

namespace Skopka.Studio;

internal sealed partial class Vault
{
    internal Guid PasswordScope => new(salt);

    // Keep the password out of managed strings and the JSON transport.
    internal byte[] PasswordReply(Guid id, string login) => Read(root =>
    {
        var entry = Entry(root, id);
        int prefix = 8 + Encoding.Unicode.GetByteCount(login);
        if (prefix > 65544) throw new InvalidDataException();
        var buffer = new byte[prefix + 65536];
        try
        {
            Encoding.Unicode.GetBytes(login, buffer.AsSpan(8));
            var reader = new System.Text.Json.Utf8JsonReader(JsonMarshal.GetRawUtf8Value(entry.GetProperty("Value")));
            if (!reader.Read()) throw new InvalidDataException();
            int bytes = reader.CopyString(MemoryMarshal.Cast<byte, char>(buffer.AsSpan(prefix))) * 2;
            if (bytes == 0) throw new InvalidDataException();
            BitConverter.TryWriteBytes(buffer, bytes);
            BitConverter.TryWriteBytes(buffer.AsSpan(4), prefix - 8);
            return buffer[..(prefix + bytes)];
        }
        finally { CryptographicOperations.ZeroMemory(buffer); }
    });
}

internal sealed partial class SecretManager
{
    internal Guid PasswordScope => Session.PasswordScope;
    internal byte[] PasswordReply(Guid id, bool credential) =>
        Session.PasswordReply(id, credential ? Details(id).Login : "");

    internal SecretTitle[] PasswordMatches(PasswordRequest query)
    {
        if (!IsOpen || !query.Valid) return [];
        var titles = AllTitles.Where(t => query.Field switch
        {
            ApiField.Password or ApiField.Credential => t.Kind == SecretKind.Login,
            ApiField.Token => t.Kind == SecretKind.Token,
            ApiField.PublicKey or ApiField.PrivateKey => t.Kind is SecretKind.Ssh or SecretKind.Age,
            _ => false
        });
        if ((query.Target?.Id ?? query.Id) is Guid id) return titles.Where(t => t.Id == id).ToArray();
        var project = Projects.SingleOrDefault(p => p.Named((query.Target?.Project ?? query.Project)!));
        if (project == null) return [];
        return titles.Where(t => t.Name.Equals(query.Target?.Name ?? query.Name, StringComparison.OrdinalIgnoreCase)
            && project.Entries.Contains(t.Id)).Take(2).ToArray();
    }

    internal FileAttachment[] ApiFiles(ApiTarget target)
    {
        var project = Projects.SingleOrDefault(p => p.Named(target.Project!));
        if (project == null) return [];
        return store.Catalog.Attachments.Where(a => a.Project == project.Id &&
            (string.Equals(a.DisplayName, target.File, StringComparison.OrdinalIgnoreCase) ||
             ProjectStore.Paths.Equals(Path.GetFileName(a.Path), target.File))).Take(2).ToArray();
    }

    internal SecretTitle? ApiFileKey(FileAttachment link)
    {
        if (!IsOpen || link.Sops == false || Attachment(link.Path) != link) return null;
        var id = Session.AttachedKey(link.Id);
        if (id == Guid.Empty || !Projects.Any(p => p.Id == link.Project && p.Entries.Contains(id))) return null;
        return AllTitles.SingleOrDefault(t => t.Id == id && t.Kind == SecretKind.Age);
    }

    internal async Task<string?> ApiPublicKey(SecretTitle title, string stored)
    {
        if (title.Kind is not (SecretKind.Ssh or SecretKind.Age)) return null;
        if (!string.IsNullOrWhiteSpace(stored))
        {
            // Do not expose free-form comments or a pasted private key through the public scope.
            if (title.Kind == SecretKind.Ssh) return AgentIdentity.Parse(stored)?.PublicKey;
            var recipient = stored.Trim();
            return System.Text.RegularExpressions.Regex.IsMatch(recipient, @"\Aage1[02-9ac-hj-np-z]{58}\z") ? recipient : null;
        }
        // Older imported keys did not always include a public half. Derive it only after consent.
        var bytes = Encoding.UTF8.GetBytes(ReadValue(title.Id));
        try
        {
            var phrase = title.Kind == SecretKind.Ssh ? ReadValue(title.Id, SecretField.Passphrase) : "";
            var parsed = await SecretGenerator.Import(bytes, title.Kind, phrase.Length == 0 ? null : phrase);
            return parsed?.Pair.Public;
        }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    internal Task<string> ApiExtract(ApiSopsValue value, Guid id)
    {
        if (ApiFileKey(value.Scope.File)?.Id != id) throw new InvalidOperationException();
        return SecretDocument.Run(["decrypt", "--input-type", value.Document.Type, "--output-type", "json",
            "--extract", value.Argument], Session.KeysFor([id]), value.Document.SopsText);
    }
}

// Read only the saved attachment. The bytes checked for consent are the ones passed to SOPS.
internal sealed record ApiSopsValue(SopsGrant Scope, Configuration Document, string Argument)
{
    internal static async Task<ApiSopsValue?> Load(FileAttachment file, string path, CancellationToken token)
    {
        if (!Path.IsPathFullyQualified(file.Path)) return null;
        await using var stream = new FileStream(file.Path, FileMode.Open, FileAccess.Read, FileShare.Read,
            4096, FileOptions.Asynchronous | FileOptions.SequentialScan);
        if (stream.Length is <= 0 or > 8_000_000) return null;
        var data = new byte[stream.Length];
        try
        {
            await stream.ReadExactlyAsync(data, token);
            using var reader = new StreamReader(new MemoryStream(data), new UTF8Encoding(false, true));
            var doc = new Configuration(reader.ReadToEnd(), token, file.Syntax ?? Configuration.FileFormat(file.Path));
            doc.RequireSops();
            var route = path.StartsWith('$') ? path : path.StartsWith('[') ? "$" + path : "$." + path;
            var node = doc.Paths.SingleOrDefault(p => p.Value == route).Key;
            if (node == null || !doc.Encrypted(node)) return null;
            return new(new(file, route, Convert.ToHexString(SHA256.HashData(data))), doc, doc.Arguments[node]);
        }
        finally { CryptographicOperations.ZeroMemory(data); }
    }
}

internal sealed partial class StudioWindow
{
    private LocalApiServer? localApi;
    private readonly PasswordGrants grants = new();

    private readonly HashSet<ApiPermission> permissions =
        [ApiPermission.Passwords, ApiPermission.PublicKeys, ApiPermission.Sops];

    private void DisableLocalApi()
    {
        localApi?.Dispose();
        localApi = null;
        permissions.Remove(ApiPermission.PrivateKeys);
        grants.Clear();
    }

    private async Task<bool> ConfirmApi(string name)
    {
        if (manager.HasPin && !await ConfirmCredential(name, Ui.Text("Текущий PIN"), Ui.Text("Включить"),
            PinInput(), manager.ConfirmStudioPin, Ui.Text("Подтвердите доступ приложений к локальному API. Каждый запрос к новым данным нужно разрешить отдельно.")))
        {
            SetStatus("");
            return false;
        }
        return !pendingSystemLock;
    }

    private Control LocalApiSetting()
    {
        var name = Ui.Text("Локальный API");
        var toggle = ConfirmedSwitch(name, localApi != null, async () =>
        {
            if (localApi != null) DisableLocalApi();
            else
            {
                if (!await ConfirmApi(Ui.Text("Включить локальный API"))) return;
                try { localApi = new LocalApiServer(RequestPassword); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Net.Sockets.SocketException)
                {
                    SetStatus(Ui.Text("Не удалось включить локальный API."), error: true);
                    return;
                }
            }
            Settings();
        });
        var hint = Ui.Text("До закрытия Studio. Отключите, чтобы отозвать все разрешения.");
        if (localApi != null) hint = $"PID {Environment.ProcessId} · {hint}";
        var rows = new StackPanel { Spacing = 10, Children = { SettingRow(name, toggle, hint) } };
        if (localApi == null) return rows;
        void Add(ApiPermission permission, string label, string? description = null)
        {
            var enabled = permissions.Contains(permission);
            var button = ConfirmedSwitch(label, enabled, async () =>
            {
                if (enabled)
                {
                    permissions.Remove(permission);
                    grants.Revoke(permission);
                }
                else if (await ConfirmApi(label) && localApi != null) permissions.Add(permission);
                else return;
                Settings();
            });
            var row = SettingRow(label, button, description);
            row.Margin = new Avalonia.Thickness(20, 0, 0, 0);
            rows.Children.Add(row);
        }
        Add(ApiPermission.Passwords, Ui.Text("Пароли и токены"));
        Add(ApiPermission.Sops, Ui.Text("Значения из файлов SOPS"));
        Add(ApiPermission.PublicKeys, Ui.Text("Публичные ключи"));
        Add(ApiPermission.PrivateKeys, Ui.Text("Приватные ключи"), Ui.Text("Подтверждение при каждом запросе."));
        return rows;
    }

    private static byte[] TextReply(string value)
    {
        var length = Encoding.Unicode.GetByteCount(value);
        if (length is <= 0 or > 65536) throw new InvalidDataException();
        var reply = new byte[8 + length];
        BitConverter.TryWriteBytes(reply, length);
        Encoding.Unicode.GetBytes(value, reply.AsSpan(8));
        return reply;
    }

    private async Task<byte[]?> RequestPassword(LocalApiPeer peer, PasswordRequest query, CancellationToken token)
    {
        bool Cancelled() => token.IsCancellationRequested || pendingSystemLock || localApi == null ||
            !query.Valid || !permissions.Contains(PasswordRequest.Permission(query.Field));
        if (Cancelled() || busy || pinDialog != null || !manager.Exists || !IsVisible) return null;
        byte[]? reply = null;
        var source = $"{Ui.Text("Запрос через локальный API")} · PID {peer.Pid}";
        await RunAction(async () =>
        {
            bool finished = false;
            using var cancel = token.Register(() => Dispatcher.UIThread.Post(() =>
            {
                if (!finished) pinDialog?.Close(false);
            }));
            try
            {
                if (!manager.IsOpen)
                {
                    if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
                    Activate();
                    if (manager.CanResumeVault) await UnlockWithPin(source);
                    else await OpenContainer(source);
                }
                if (Cancelled() || !manager.IsOpen) return;
                var scope = manager.PasswordScope;
                ApiSopsValue? sops = null;
                SecretTitle title;
                if (query.Field == ApiField.Sops)
                {
                    var target = query.Target!;
                    var files = manager.ApiFiles(target);
                    if (files.Length > 1) { reply = BitConverter.GetBytes(LocalApiServer.Ambiguous); return; }
                    if (files.Length == 0 || manager.ApiFileKey(files[0]) is not { } key) return;
                    title = key;
                    sops = await Task.Run(() => ApiSopsValue.Load(files[0], target.Path!, token), token);
                    if (sops == null || Cancelled() || !manager.IsOpen || scope != manager.PasswordScope) return;
                }
                else
                {
                    var matches = manager.PasswordMatches(query);
                    if (matches.Length > 1) { reply = BitConverter.GetBytes(LocalApiServer.Ambiguous); return; }
                    if (matches.Length == 0) return;
                    title = matches[0];
                }
                var details = manager.Details(title.Id);
                if (details.Expires < DateOnly.FromDateTime(DateTime.Today) ||
                    query.Credential && string.IsNullOrWhiteSpace(details.Login) ||
                    ((query.Field != ApiField.PublicKey || string.IsNullOrWhiteSpace(details.PublicKey)) &&
                        !manager.HasValue(title.Id, SecretField.Value))) return;

                var grant = new PasswordGrant(peer, query.Session, scope, title.Id, details.Updated, query.Field, sops?.Scope);
                bool approved = grants.Allows(grant, Environment.TickCount64);
                bool once = query.Field == ApiField.PrivateKey;
                if (!approved)
                {
                    var path = new FolderIndex(manager.Folders);
                    var locations = manager.Projects.Where(p => p.Entries.Contains(title.Id)).Select(p =>
                        path.FolderFor(p.Id, title.Id) is Guid folder ? p.Name + " › " + path.Path(folder) : p.Name);
                    var field = Ui.Text(query.Field switch
                    {
                        ApiField.Password => "Пароль",
                        ApiField.Credential => "Логин и пароль",
                        ApiField.Token => "Токен / API-ключ",
                        ApiField.PublicKey => "Публичный ключ",
                        ApiField.PrivateKey => "Приватный ключ",
                        ApiField.Sops => "Значение SOPS",
                        _ => throw new InvalidOperationException()
                    });
                    var target = sops == null
                        ? $"{title.Name.ReplaceLineEndings(" ")}\n{string.Join(", ", locations).ReplaceLineEndings(" ")}\nID {title.Id}"
                        : $"{sops.Scope.FieldPath}\n{query.Target!.Project} · {sops.Scope.File.Path.ReplaceLineEndings(" ")}\nage · {title.Name.ReplaceLineEndings(" ")}";
                    var message = $"{field} · {target}\n\n{peer.Image}\nPID {peer.Pid}\n\n" + Ui.Text(once
                        ? "Приложение получит приватный ключ. Проверьте путь и PID. Разрешение действует один раз."
                        : "Проверьте путь и PID приложения. Все скрипты в этом сеансе приложения смогут запрашивать эти данные в течение двух часов.");
                    if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
                    Activate();
                    if (!await ConfirmDiscard(message: message, title: source,
                        discard: once ? "Разрешить один раз" : "Разрешить на 2 часа", keep: "Отклонить")) return;
                }
                bool Available() => !Cancelled() && manager.IsOpen && scope == manager.PasswordScope &&
                    manager.Details(title.Id).Updated == grant.Updated && !(details.Expires < DateOnly.FromDateTime(DateTime.Today));
                if (!Available()) return;
                if (sops != null)
                {
                    var value = await manager.ApiExtract(sops, title.Id);
                    if (!Available() || manager.ApiFileKey(sops.Scope.File)?.Id != title.Id) return;
                    reply = TextReply(value);
                }
                else if (query.Field == ApiField.PublicKey)
                {
                    var publicKey = await manager.ApiPublicKey(title, details.PublicKey);
                    if (publicKey == null || !Available()) return;
                    reply = TextReply(publicKey);
                }
                else reply = manager.PasswordReply(title.Id, query.Credential);
                if (!approved && !once && !Cancelled()) grants.Allow(grant, Environment.TickCount64);
            }
            finally
            {
                finished = true;
                if (status.Text == Ui.Text("Выполняется…")) SetStatus("");
            }
        });
        if (!Cancelled() && manager.IsOpen) return reply;
        if (reply != null) CryptographicOperations.ZeroMemory(reply);
        return null;
    }
}
