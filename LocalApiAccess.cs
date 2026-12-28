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
    internal byte[] PasswordReply(Guid id, string login, bool? browserSession = null) => Read(root =>
    {
        var entry = Entry(root, id);
        // Only browser requests with an explicit Automatic flag expect the session marker.
        int header = browserSession.HasValue ? 12 : 8;
        int loginBytes = Encoding.Unicode.GetByteCount(login);
        if (loginBytes > 65536) throw new InvalidDataException();
        int prefix = header + loginBytes;
        var buffer = new byte[prefix + 65536];
        try
        {
            Encoding.Unicode.GetBytes(login, buffer.AsSpan(header));
            var reader = new System.Text.Json.Utf8JsonReader(JsonMarshal.GetRawUtf8Value(entry.GetProperty("Value")));
            if (!reader.Read()) throw new InvalidDataException();
            int bytes = reader.CopyString(MemoryMarshal.Cast<byte, char>(buffer.AsSpan(prefix))) * 2;
            if (bytes == 0) throw new InvalidDataException();
            BitConverter.TryWriteBytes(buffer, bytes);
            BitConverter.TryWriteBytes(buffer.AsSpan(4), loginBytes);
            if (browserSession.HasValue) BitConverter.TryWriteBytes(buffer.AsSpan(8), browserSession.Value ? 1 : 0);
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

    // Only an entry ID can have multiple candidate projects. Explicit names and
    // file attachments must never borrow a grant from another project sharing the key.
    internal StudioProject[] ApiProjects(PasswordRequest query, SecretTitle title, FileAttachment? file)
    {
        var members = Projects.Where(p => p.Entries.Contains(title.Id)).ToArray();
        if (file != null) return members.Where(p => p.Id == file.Project).ToArray();
        if ((query.Target?.Project ?? query.Project) is string name)
            return members.Where(p => p.Named(name)).ToArray();
        if (members.Length == 0) return [StudioProject.UnassignedOption];
        return members.OrderByDescending(p => p.Named(title.Project)).ToArray();
    }

    internal FileAttachment[] ApiFiles(ApiTarget target)
    {
        if (target.Id is Guid fileId)
            return store.Catalog.Attachments.Where(a => a.Id == fileId).Take(2).ToArray();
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
        if (ApiFileKey(value.File)?.Id != id) throw new InvalidOperationException();
        return SecretDocument.Run(["decrypt", "--input-type", value.Document.Type, "--output-type", "json",
            "--extract", value.Argument], Session.KeysFor([id]), value.Document.SopsText);
    }
}

// Read only the saved attachment. The bytes checked for consent are the ones passed to SOPS.
internal sealed record ApiSopsValue(FileAttachment File, string FieldPath, Configuration Document, string Argument)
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
            return new(file, route, doc, doc.Arguments[node]);
        }
        finally { CryptographicOperations.ZeroMemory(data); }
    }
}

internal sealed partial class StudioWindow
{
    private LocalApiServer? localApi;
    private readonly ApiGrants grants = new();

    private readonly HashSet<ApiPermission> permissions =
        [ApiPermission.Passwords, ApiPermission.PublicKeys, ApiPermission.Sops];

    // Only the listener and category choices survive a restart. Process grants never leave memory.
    private string ApiSettingsPath => Path.Combine(preferences, "local-api.bin");
    private sealed record ApiSettings(bool Enabled, string[] Categories);

    private static bool ApiSettingsError(Exception ex) => ex is IOException or UnauthorizedAccessException
        or InvalidDataException or CryptographicException or System.Text.Json.JsonException;

    private void RestoreLocalApi()
    {
        if (localApi != null || !File.Exists(ApiSettingsPath)) return;
        try
        {
            using var file = File.OpenRead(ApiSettingsPath);
            if (file.Length is < 1 or > 4096) throw new InvalidDataException();
            if (!OperatingSystem.IsWindows() &&
                (File.GetUnixFileMode(file.SafeFileHandle) & ~(UnixFileMode.UserRead | UnixFileMode.UserWrite)) != 0)
                throw new InvalidDataException();
            var data = new byte[file.Length];
            file.ReadExactly(data);
            if (OperatingSystem.IsWindows())
                data = ProtectedData.Unprotect(data, "Studio.LocalApi.v1"u8.ToArray(), DataProtectionScope.CurrentUser);
            var saved = System.Text.Json.JsonSerializer.Deserialize<ApiSettings>(data);
            if (saved?.Categories == null) throw new InvalidDataException();
            var allowed = new HashSet<ApiPermission>();
            foreach (var name in saved.Categories)
            {
                if (!Enum.TryParse<ApiPermission>(name, out var item) || Enum.GetName(item) != name || !allowed.Add(item))
                    throw new InvalidDataException();
            }
            if (!saved.Enabled) allowed.Remove(ApiPermission.PrivateKeys);
            permissions.Clear();
            permissions.UnionWith(allowed);
            if (saved.Enabled) localApi = new LocalApiServer(RequestPassword);
        }
        catch (Exception ex) when (ApiSettingsError(ex) || ex is System.Net.Sockets.SocketException)
        {
            SetStatus(Ui.Text("Не удалось включить локальный API."), error: true);
        }
    }

    private bool SaveApiSettings()
    {
        try
        {
            Directory.CreateDirectory(preferences);
            var data = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(
                new ApiSettings(localApi != null, permissions.Select(p => p.ToString()).ToArray()));
            if (OperatingSystem.IsWindows())
                data = ProtectedData.Protect(data, "Studio.LocalApi.v1"u8.ToArray(), DataProtectionScope.CurrentUser);
            AtomicFile.Write(ApiSettingsPath, data);
            return true;
        }
        catch (Exception ex) when (ApiSettingsError(ex))
        {
            SetStatus(Ui.Text("Не удалось сохранить настройки API. После перезапуска проверьте разрешения."), error: true);
            return false;
        }
    }

    private void StopLocalApi()
    {
        localApi?.Dispose();
        localApi = null;
        grants.Clear();
        manager.ClearBrowserGrants();
    }

    private async Task<bool> ConfirmApi(string name, string? hint = null)
    {
        if (manager.HasPin && !await ConfirmSettingsPin(name, Ui.Text("Включить"),
            manager.ConfirmStudioPin, hint ?? Ui.Text("Срок доступа выбирается при подтверждении запроса. Для приватных ключей подтверждайте каждый запрос.")))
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
            if (localApi != null)
            {
                StopLocalApi();
                permissions.Remove(ApiPermission.PrivateKeys);
                Settings();
                SaveApiSettings();
                return;
            }
            else
            {
                if (!await ConfirmApi(Ui.Text("Включить локальный API"))) return;
                try
                {
                    localApi = new LocalApiServer(RequestPassword);
                    if (!SaveApiSettings()) { StopLocalApi(); return; }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Net.Sockets.SocketException)
                {
                    SetStatus(Ui.Text("Не удалось включить локальный API."), error: true);
                    return;
                }
            }
            Settings();
        });
        var hint = Ui.Text("Запускать вместе со Studio. При выходе разрешения процессов сбрасываются.");
        if (localApi != null) hint = $"PID {Environment.ProcessId} · {hint}";
        var rows = new StackPanel { Spacing = 10, Children = { SettingRow(name, toggle, hint) } };
        void Add(ApiPermission permission, string? description = null)
        {
            var label = ApiCategoryName(permission);
            var enabled = permissions.Contains(permission);
            var button = ConfirmedSwitch(label, enabled, async () =>
            {
                if (enabled)
                {
                    permissions.Remove(permission);
                    grants.Revoke(permission);
                    if (permission == ApiPermission.Passwords) manager.ClearBrowserGrants();
                    Settings();
                    SaveApiSettings();
                    return;
                }
                else if (await ConfirmApi(label) && localApi != null)
                {
                    permissions.Add(permission);
                    if (!SaveApiSettings()) { permissions.Remove(permission); return; }
                }
                else return;
                Settings();
            });
            var row = SettingRow(label, button, description);
            row.Margin = new Avalonia.Thickness(20, 0, 0, 0);
            rows.Children.Add(row);
        }
        if (localApi != null)
        {
            Add(ApiPermission.Passwords);
            Add(ApiPermission.Sops);
            Add(ApiPermission.PublicKeys);
            Add(ApiPermission.PrivateKeys, Ui.Text("Подтверждение при каждом запросе."));
        }
#if WINDOWS
        rows.Children.Add(BrowserSetting());
#endif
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

    private static string ApiCategoryName(ApiPermission category) => Ui.Text(category switch
    {
        ApiPermission.Passwords => "Пароли и токены",
        ApiPermission.Sops => "Значения из файлов SOPS",
        ApiPermission.PublicKeys => "Публичные ключи",
        ApiPermission.PrivateKeys => "Приватные ключи",
        _ => throw new ArgumentOutOfRangeException(nameof(category))
    });

    private async Task<ApiDuration?> ConfirmApiGrant(LocalApiPeer peer, string source, StudioProject project,
        SecretTitle title, ApiField field, ApiSopsValue? sops, ApiPermission[] categories)
    {
        var projectName = project.Name.ReplaceLineEndings(" ");
        var entryName = title.Name.ReplaceLineEndings(" ");
        var requested = Ui.Text(field switch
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
            ? $"{entryName}\nID {title.Id}"
            : $"{sops.FieldPath}\n{sops.File.Path.ReplaceLineEndings(" ")}\n{Ui.Text("ID файла")} · {sops.File.Id}\nage · {entryName}";
        var message = $"{peer.Image}\nPID {peer.Pid}\n\n{Ui.Text("Проект")} · {projectName}\n{requested} · {target}";
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate();
        if (field == ApiField.PrivateKey)
        {
            message += "\n\n" + Ui.Text("Приложение получит приватный ключ. Проверьте путь и PID. Разрешение действует один раз.");
            return await ConfirmDiscard(message: message, title: source, discard: "Разрешить один раз", keep: "Отклонить")
                ? ApiDuration.Once : null;
        }

        (ApiDuration Duration, string Name)[] options =
        [
            (ApiDuration.Once, "Один раз"), (ApiDuration.Minutes15, "15 минут"), (ApiDuration.Hour, "1 час"),
            (ApiDuration.Hours2, "2 часа"), (ApiDuration.Hours4, "4 часа"), (ApiDuration.Hours8, "8 часов"),
            (ApiDuration.Session, "До конца сеанса")
        ];
        var picker = new ComboBox
        {
            ItemsSource = options.Select(o => Ui.Text(o.Name)).ToArray(),
            SelectedIndex = Array.FindIndex(options, o => o.Duration == ApiDuration.Hours2),
            HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Stretch
        };
        ApiDuration Selection() => picker.SelectedIndex < 0 ? ApiDuration.Once : options[picker.SelectedIndex].Duration;
        var scope = Ui.Text(project.Id == Guid.Empty ? "Только эта запись" : "Весь проект");
        var summary = $"{scope}\n{string.Join(" · ", categories.Select(ApiCategoryName))}\n\n" +
            Ui.Text("Доступ получат все скрипты в этом процессе. Приватные ключи всегда требуют отдельного подтверждения.");
        var explanation = Label(summary);
        picker.SelectionChanged += (_, _) => explanation.Text = Selection() switch
        {
            ApiDuration.Once => Ui.Text("Только текущий запрос. Следующий запрос потребует подтверждения."),
            ApiDuration.Session => summary + "\n\n" + Ui.Text("До завершения процесса, отключения API или выхода из Studio."),
            _ => summary
        };
        var body = new StackPanel { Spacing = 14, Children =
        {
            Label(message), Labeled(Ui.Text("Срок доступа"), picker), explanation
        } };
        var scroll = new ScrollViewer { Content = body, MaxHeight = Math.Clamp(Bounds.Height - 190, 260, 540) };
        return await ConfirmAction(source, scroll, "Разрешить", "Отклонить") ? Selection() : null;
    }

    private async Task<byte[]?> RequestPassword(LocalApiPeer peer, PasswordRequest query, CancellationToken token)
    {
        bool Cancelled() => token.IsCancellationRequested || pendingSystemLock || localApi == null ||
            !query.Valid || !permissions.Contains(PasswordRequest.Permission(query.Field));
        if (Cancelled() || !IsVisible && !(hiddenInTray && query.Field == ApiField.Browser)) return null;
        if (query.Field == ApiField.Browser)
        {
            if (!OperatingSystem.IsWindows() ||
                !string.Equals(peer.Image, Environment.ProcessPath, StringComparison.OrdinalIgnoreCase)) return null;
            // A page load must never unlock the vault, bring Studio forward or open a consent dialog.
            var target = query.Target!;
            if (target.Kind == "browserStatus")
                return BrowserSite.Result(busy || pinDialog != null ? "busy" : !manager.Exists ? "empty" :
                    manager.IsOpen ? "ready" : "locked");
            if (busy || pinDialog != null || !manager.Exists) return null;
            if (target.Kind == "browserSelect")
                return manager.IsOpen ? manager.SelectBrowserAccount(peer, target) : null;
            if (target.Automatic == true)
            {
                if (!manager.IsOpen) return null;
                return target.Kind == "browserAccounts"
                    ? manager.AccountListReply(peer, target.Origin!, manager.BrowserAccounts(target.Origin!), true, true)
                    : manager.AutomaticBrowserReply(peer, target.Origin!);
            }
        }
        else if (busy || pinDialog != null || !manager.Exists) return null;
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
                    BringStudioForward();
                    if (manager.CanResumeVault) await UnlockWithPin(source);
                    else await OpenContainer(source);
                }
                if (Cancelled() || !manager.IsOpen) return;
                // Browser approvals never inherit or create project grants.
                if (query.Field == ApiField.Browser)
                {
                    if (query.Target!.Kind == "browserSave")
                    {
                        reply = await ConfirmBrowserSave(source, query.Target, Cancelled);
                        return;
                    }
                    var revision = manager.BrowserRevision;
                    var origin = query.Target!.Origin!;
                    bool list = query.Target.Kind == "browserAccounts";
                    var (accounts, remember) = await ChooseBrowserAccount(peer, source, origin, list);
                    if (accounts.Length == 0 || Cancelled() || !manager.IsOpen || revision != manager.BrowserRevision ||
                        accounts.Any(a => a.Expires < DateOnly.FromDateTime(DateTime.Today))) return;
                    if (list) reply = manager.AccountListReply(peer, origin, accounts, remember, false);
                    else
                    {
                        reply = manager.BrowserReply(accounts[0], query.Target.Automatic.HasValue ? remember : null);
                        if (remember && !Cancelled()) manager.RememberBrowserAccount(peer, origin, accounts[0]);
                    }
                    return;
                }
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

                var category = PasswordRequest.Permission(query.Field);
                var projects = manager.ApiProjects(query, title, sops?.File);
                if (projects.Length == 0) return;
                ApiGrant GrantFor(StudioProject p) => new(peer, scope, p.Id, p.Id == Guid.Empty ? title.Id : null);
                var now = Environment.TickCount64;
                var authorized = projects.FirstOrDefault(p => grants.Allows(GrantFor(p), category, now));
                var project = authorized ?? projects[0];
                var grant = GrantFor(project);
                var duration = ApiDuration.Once;
                ApiPermission[] categories = [];
                if (authorized == null)
                {
                    if (category != ApiPermission.PrivateKeys)
                        categories = project.Id == Guid.Empty ? [category] :
                            permissions.Where(p => p != ApiPermission.PrivateKeys).Order().ToArray();
                    if (await ConfirmApiGrant(peer, source, project, title, query.Field, sops, categories) is not { } choice) return;
                    duration = choice;
                }
                var confirmedAt = Environment.TickCount64;
                bool Available() => !Cancelled() && manager.IsOpen && scope == manager.PasswordScope &&
                    (authorized == null || grants.Allows(grant, category, Environment.TickCount64)) &&
                    manager.Details(title.Id).Updated == details.Updated && !(details.Expires < DateOnly.FromDateTime(DateTime.Today)) &&
                    manager.ApiProjects(query, title, sops?.File).Any(p => p.Id == project.Id);
                if (!Available()) return;
                if (sops != null)
                {
                    var value = await manager.ApiExtract(sops, title.Id);
                    if (!Available() || manager.ApiFileKey(sops.File)?.Id != title.Id) return;
                    reply = TextReply(value);
                }
                else if (query.Field == ApiField.PublicKey)
                {
                    var publicKey = await manager.ApiPublicKey(title, details.PublicKey);
                    if (publicKey == null || !Available()) return;
                    reply = TextReply(publicKey);
                }
                else reply = manager.PasswordReply(title.Id, query.Credential);
                if (categories.Length > 0 && !Cancelled()) grants.Allow(grant, categories, duration, confirmedAt);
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
