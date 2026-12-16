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
        var titles = AllTitles.Where(t => t.Kind == SecretKind.Login);
        if (query.Id is Guid id) return titles.Where(t => t.Id == id).ToArray();
        var project = Projects.SingleOrDefault(p => p.Named(query.Project!));
        if (project == null) return [];
        return titles.Where(t => t.Name.Equals(query.Name, StringComparison.OrdinalIgnoreCase)
            && project.Entries.Contains(t.Id)).Take(2).ToArray();
    }
}

internal sealed partial class StudioWindow
{
    private LocalApiServer? localApi;
    private readonly PasswordGrants grants = new();

    private void DisableLocalApi()
    {
        localApi?.Dispose();
        localApi = null;
        grants.Clear();
    }

    private Control LocalApiSetting()
    {
        var name = Ui.Text("Локальный API");
        var toggle = ConfirmedSwitch(name, localApi != null, async () =>
        {
            if (localApi != null) DisableLocalApi();
            else
            {
                if (manager.HasPin && !await ConfirmCredential(Ui.Text("Включить локальный API"),
                    Ui.Text("Текущий PIN"), Ui.Text("Включить"), PinInput(), manager.ConfirmStudioPin,
                    Ui.Text("Подтвердите доступ приложений к запросу паролей. Каждую запись нужно разрешить отдельно.")))
                {
                    SetStatus("");
                    return;
                }
                if (pendingSystemLock) return;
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
        return SettingRow(name, toggle, hint);
    }

    private async Task<byte[]?> RequestPassword(LocalApiPeer peer, PasswordRequest query, CancellationToken token)
    {
        bool Cancelled() => token.IsCancellationRequested || pendingSystemLock || localApi == null;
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
                var matches = manager.PasswordMatches(query);
                if (matches.Length > 1) { reply = BitConverter.GetBytes(LocalApiServer.Ambiguous); return; }
                if (matches.Length == 0) return;
                var title = matches[0];
                var details = manager.Details(title.Id);
                if (details.Expires < DateOnly.FromDateTime(DateTime.Today) ||
                    query.Credential && string.IsNullOrWhiteSpace(details.Login) ||
                    !manager.HasValue(title.Id, SecretField.Value)) return;

                var grant = new PasswordGrant(peer, query.Session, manager.PasswordScope, title.Id, details.Updated, query.Credential);
                bool approved = grants.Allows(grant, Environment.TickCount64);
                if (!approved)
                {
                    var path = new FolderIndex(manager.Folders);
                    var locations = manager.Projects.Where(p => p.Entries.Contains(title.Id)).Select(p =>
                        path.FolderFor(p.Id, title.Id) is Guid folder ? p.Name + " › " + path.Path(folder) : p.Name);
                    var names = string.Join(", ", locations);
                    var field = Ui.Text(query.Credential ? "Логин и пароль" : "Пароль");
                    var message = $"{peer.Image}\nPID {peer.Pid}\n\n{field} · {title.Name.ReplaceLineEndings(" ")}\n{names.ReplaceLineEndings(" ")}\nID {title.Id}\n\n" +
                        Ui.Text("Проверьте путь и PID приложения. Все скрипты в этом сеансе приложения смогут запрашивать эти данные в течение двух часов.");
                    if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
                    Activate();
                    if (!await ConfirmDiscard(message: message, title: source, discard: "Разрешить на 2 часа", keep: "Отклонить")) return;
                }
                if (Cancelled() || !manager.IsOpen || grant.Scope != manager.PasswordScope) return;
                reply = manager.PasswordReply(title.Id, query.Credential);
                if (!approved && !Cancelled()) grants.Allow(grant, Environment.TickCount64);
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
