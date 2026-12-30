using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Avalonia.Controls;
using Avalonia.Layout;

namespace Skopka.Studio;

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record BrowserSave([property: JsonPropertyName("login")] string Login,
    [property: JsonPropertyName("password")] string Password)
{
    internal bool Valid => Login is { Length: <= 256 } && !Login.Any(char.IsControl) &&
        Password is { Length: > 0 and <= 768 } && !Password.Any(char.IsControl);
    public override string ToString() => "[browser save]";
}

internal static class BrowserSite
{
    internal static byte[] Result(string state)
    {
        var data = JsonSerializer.SerializeToUtf8Bytes(new { state });
        var reply = new byte[4 + data.Length];
        BitConverter.TryWriteBytes(reply, data.Length);
        data.CopyTo(reply, 4);
        return reply;
    }

    internal const int MaxListBytes = 900 * 1024;
    // The browser supplies a serialized origin, never a page URL or a domain suffix.
    internal static bool IsOrigin(string? value) =>
        value is { Length: > 8 and <= 300 } && value == Origin(value);

    internal static string? Origin(string service)
    {
        if (!service.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ||
            service.Contains('\\') || service.Any(char.IsControl) ||
            !Uri.TryCreate(service, UriKind.Absolute, out var url) ||
            url.HostNameType is not (UriHostNameType.Dns or UriHostNameType.IPv4 or UriHostNameType.IPv6))
            return null;

        // Reject userinfo, escapes, ambiguous IP spellings and noncanonical authorities.
        // Use the browser's ASCII (punycode) spelling for international domain names.
        var authority = service.AsSpan(8);
        int end = authority.IndexOfAny('/', '?', '#');
        if (end >= 0) authority = authority[..end];
        if (!System.Text.Ascii.IsValid(authority)) return null;
        string host = url.Host.ToLowerInvariant();
        string address = url.IsDefaultPort ? host : $"{host}:{url.Port}";
        if (!authority.Equals(address, StringComparison.OrdinalIgnoreCase) &&
            !(url.IsDefaultPort && authority.Equals(host + ":443", StringComparison.OrdinalIgnoreCase)))
            return null;
        return "https://" + address;
    }
}

internal sealed record BrowserAccount(SecretTitle Title, string Login, DateOnly? Expires, DateTimeOffset? Updated)
{
    public override string ToString() => (Login.Length == 0 ? Title.ToString() : $"{Login} · {Title}")
        .ReplaceLineEndings(" ");
}

internal sealed partial class Vault
{
    // Scan the encrypted vault once. Only matching account metadata leaves this projection.
    internal BrowserAccount[] BrowserAccounts(string origin, bool includeEmpty = false) => Read(root =>
    {
        var matches = new List<BrowserAccount>();
        var today = DateOnly.FromDateTime(DateTime.Today);
        var projects = Library.ByEntry(ResolveProjects(
            root.GetProperty("Memberships").Deserialize<Dictionary<Guid, Guid[]>>()!));
        foreach (var entry in Secrets(root))
        {
            var title = entry.GetProperty("Title");
            if (title.GetProperty("Kind").GetInt32() != (int)SecretKind.Login ||
                !includeEmpty && entry.GetProperty("Value").ValueEquals("")) continue;
            var details = entry.GetProperty("Details");
            if (!details.TryGetProperty("Service", out var service) || service.GetString() is not string url ||
                BrowserSite.Origin(url) != origin) continue;
            var expires = details.TryGetProperty("Expires", out var date) ? date.Deserialize<DateOnly?>() : null;
            if (expires < today) continue;
            var login = details.TryGetProperty("Login", out var name) ? name.GetString() : null;
            var updated = details.TryGetProperty("Updated", out var stamp) ? stamp.Deserialize<DateTimeOffset?>() : null;
            matches.Add(new(Library.ResolveTitle(title.Deserialize<SecretTitle>()!, projects), login ?? "", expires, updated));
        }
        return matches.ToArray();
    });
}

internal sealed partial class SecretManager
{
    // The OS identifies the native port's process. No caller-supplied session ID
    // can transfer a grant to another browser, profile or connection.
    private readonly Dictionary<(LocalApiPeer Peer, Guid Vault, string Origin), (Guid Id, DateTimeOffset? Updated)>
        browserGrants = [];

    // Keep multi-account approval separate from legacy single-entry grants.
    // A ticket authorizes exactly one selection, including in an approved session.
    private sealed record AccountGrant(Dictionary<Guid, DateTimeOffset?> Entries, bool Session,
        Guid Ticket, long Deadline, bool Automatic);
    private readonly Dictionary<(LocalApiPeer Peer, Guid Vault, string Origin), AccountGrant> accountGrants = [];

    internal void ClearBrowserGrants()
    {
        browserGrants.Clear();
        accountGrants.Clear();
    }

    private AccountGrant? CurrentAccounts(LocalApiPeer peer, string origin, BrowserAccount[] matches)
    {
        var key = (peer, PasswordScope, origin);
        if (!accountGrants.TryGetValue(key, out var saved)) return null;
        // A changed set must not silently turn a choice into a single automatic fill.
        if (saved.Entries.Count != matches.Length ||
            matches.Any(a => !saved.Entries.TryGetValue(a.Title.Id, out var stamp) || stamp != a.Updated))
        {
            accountGrants.Remove(key);
            return null;
        }
        return saved;
    }

    internal bool ApprovedAccounts(LocalApiPeer peer, string origin, BrowserAccount[] matches) =>
        CurrentAccounts(peer, origin, matches)?.Session == true;

    internal byte[]? AccountListReply(LocalApiPeer peer, string origin, BrowserAccount[] matches,
        bool session, bool automatic)
    {
        if ((automatic && !ApprovedAccounts(peer, origin, matches)) || matches.Length == 0) return null;
        var ticket = Guid.NewGuid();
        var siteKey = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{PasswordScope:N}|{origin}")));
        var data = JsonSerializer.SerializeToUtf8Bytes(new
        {
            session, ticket, siteKey,
            accounts = matches.Select(a => new { id = a.Title.Id, login = a.Login, title = a.Title.ToString() })
        });
        try
        {
            if (data.Length > BrowserSite.MaxListBytes) return null;
            var reply = new byte[4 + data.Length];
            BitConverter.TryWriteBytes(reply, data.Length);
            data.CopyTo(reply, 4);
            var key = (peer, PasswordScope, origin);
            if (accountGrants.Count >= 256 && !accountGrants.ContainsKey(key)) accountGrants.Clear();
            accountGrants[key] = new(matches.ToDictionary(a => a.Title.Id, a => a.Updated),
                session, ticket, Environment.TickCount64 + 120000, automatic);
            return reply;
        }
        finally { CryptographicOperations.ZeroMemory(data); }
    }

    internal byte[]? SelectBrowserAccount(LocalApiPeer peer, ApiTarget target)
    {
        var key = (peer, PasswordScope, target.Origin!);
        if (!accountGrants.TryGetValue(key, out var grant) || grant.Ticket != target.Ticket ||
            grant.Automatic != target.Automatic || Environment.TickCount64 >= grant.Deadline) return null;
        var matches = BrowserAccounts(target.Origin!);
        if (CurrentAccounts(peer, target.Origin!, matches) == null) return null;
        if (grant.Session) accountGrants[key] = grant with { Ticket = Guid.Empty };
        else accountGrants.Remove(key);
        var selected = matches.SingleOrDefault(a => a.Title.Id == target.Id);
        return selected == null ? null : BrowserReply(selected, grant.Session);
    }

    internal BrowserAccount? ApprovedBrowserAccount(LocalApiPeer peer, string origin, BrowserAccount[] matches)
    {
        var key = (peer, PasswordScope, origin);
        if (!browserGrants.TryGetValue(key, out var grant)) return null;
        var account = matches.SingleOrDefault(a => a.Title.Id == grant.Id && a.Updated == grant.Updated);
        if (account == null) browserGrants.Remove(key);
        return account;
    }

    internal void RememberBrowserAccount(LocalApiPeer peer, string origin, BrowserAccount account)
    {
        if (browserGrants.ContainsKey((peer, PasswordScope, origin))) return;
        if (browserGrants.Count >= 256) browserGrants.Clear();
        browserGrants[(peer, PasswordScope, origin)] = (account.Title.Id, account.Updated);
    }

    internal byte[] BrowserReply(BrowserAccount account, bool? sessionGranted) =>
        Session.PasswordReply(account.Title.Id, account.Login, sessionGranted);

    internal byte[]? AutomaticBrowserReply(LocalApiPeer peer, string origin)
    {
        if (!IsOpen || !browserGrants.ContainsKey((peer, PasswordScope, origin))) return null;
        var approved = ApprovedBrowserAccount(peer, origin, BrowserAccounts(origin));
        return approved == null ? null : BrowserReply(approved, true);
    }

    internal BrowserAccount[] BrowserAccounts(string origin) =>
        IsOpen && BrowserSite.IsOrigin(origin) ? Session.BrowserAccounts(origin) : [];
    internal object BrowserRevision => Session.Revision;

    internal BrowserAccount[] SaveCandidates(string origin, string login) =>
        Session.BrowserAccounts(origin, includeEmpty: true).Where(a => a.Login == login).ToArray();

    internal string SaveBrowserPassword(string origin, BrowserSave entry, Guid? id, string name, string project)
    {
        if (id is Guid selected)
        {
            if (!SaveCandidates(origin, entry.Login).Any(a => a.Title.Id == selected)) return "denied";
            var current = Session.Library.Secrets.Single(e => e.Title.Id == selected);
            if (current.Value == entry.Password) return "unchanged";
            SaveEntry(current with { Value = entry.Password }, Related(selected));
        }
        else
        {
            var title = new SecretTitle(Guid.Empty, project, name, SecretKind.Login);
            SaveEntry(new ProjectSecret(title, entry.Password)
                { Details = new SecretDetails { Login = entry.Login, Service = origin } }, []);
        }
        foreach (var key in browserGrants.Keys.Where(k => k.Origin == origin).ToArray()) browserGrants.Remove(key);
        foreach (var key in accountGrants.Keys.Where(k => k.Origin == origin).ToArray()) accountGrants.Remove(key);
        return id.HasValue ? "updated" : "saved";
    }
}

internal sealed partial class StudioWindow
{
    private async Task<byte[]?> ConfirmBrowserSave(string source, ApiTarget target, Func<bool> cancelled)
    {
        if (PendingEdits().Form) return BrowserSite.Result("busy");
        var revision = manager.BrowserRevision;
        var entry = target.Entry!;
        var origin = target.Origin!;
        bool Available() => !cancelled() && manager.IsOpen && revision == manager.BrowserRevision && !PendingEdits().Form;
        BringStudioForward();
        if (entry.Login.Length == 0)
        {
            var login = new TextBox { MaxLength = 256 };
            var prompt = new StackPanel { Spacing = 12, Children = {
                Label(origin, 19), Label(Ui.Text("Сайт не указал логин. Введите его или оставьте поле пустым.")),
                Labeled(Ui.Text("Логин"), login) } };
            if (!await ConfirmAction(source, prompt, "Далее", "Отклонить") || !Available()) return null;
            entry = entry with { Login = login.Text ?? "" };
            if (!entry.Valid) return null;
        }
        var matches = manager.SaveCandidates(origin, entry.Login);
        bool update = matches.Length > 0;
        var project = manager.NewEntryProject;
        var name = new TextBox { Text = entry.Login.Length == 0 ? origin[8..] : $"{origin[8..]} · {entry.Login}" };
        var picker = new ComboBox { ItemsSource = matches, SelectedIndex = matches.Length == 1 ? 0 : -1,
            HorizontalAlignment = HorizontalAlignment.Stretch };
        var panel = new StackPanel { Spacing = 12 };
        panel.Children.Add(Label(Ui.Text(update ? "Обновить пароль из браузера?" : "Сохранить пароль из браузера?"), 16));
        panel.Children.Add(Label(origin, 19));
        panel.Children.Add(Label($"{Ui.Text("Логин")} · {(entry.Login.Length == 0 ? "—" : entry.Login)}"));
        if (update)
        {
            if (matches.Length == 1) panel.Children.Add(Label(matches[0].Title.ToString()));
            else panel.Children.Add(Labeled(Ui.Text("Выберите запись"), picker));
            var accountId = Label("", 13);
            void ShowId() => accountId.Text = picker.SelectedItem is BrowserAccount a ? $"ID {a.Title.Id}" : "";
            picker.SelectionChanged += (_, _) => ShowId();
            ShowId();
            panel.Children.Add(accountId);
        }
        else
        {
            panel.Children.Add(Label(project.Length == 0 ? Ui.Text("Без проекта") : project));
            panel.Children.Add(Labeled(Ui.Text("Название"), name));
        }
        var content = new ScrollViewer { Content = panel, MaxHeight = Math.Clamp(Bounds.Height - 190, 260, 540) };
        if (!await ConfirmAction(source, content, update ? "Обновить пароль" : "Сохранить", "Отклонить") ||
            !Available()) return null;
        var selected = picker.SelectedItem as BrowserAccount;
        if (update && selected == null) return null;
        var state = manager.SaveBrowserPassword(origin, entry, selected?.Title.Id, name.Text ?? "", project);
        if (state is "updated" or "saved")
        {
            if (section == secretsNav) RefreshSecretList();
            else RefreshProjects();
        }
        return BrowserSite.Result(state);
    }

    private async Task<(BrowserAccount[] Accounts, bool Remember)> ChooseBrowserAccount(
        LocalApiPeer peer, string source, string origin, bool list)
    {
        var matches = manager.BrowserAccounts(origin);
        if (matches.Length == 0) return ([], false);
        if (list && manager.ApprovedAccounts(peer, origin, matches)) return (matches, true);
        if (!list && manager.ApprovedBrowserAccount(peer, origin, matches) is { } approved) return ([approved], true);
        var picker = new ComboBox
        {
            HorizontalAlignment = HorizontalAlignment.Stretch, ItemsSource = matches, SelectedIndex = 0
        };
        var account = Label("", 14);
        void Describe()
        {
            account.Text = picker.SelectedItem is BrowserAccount item
                ? $"{item.Title.ToString().ReplaceLineEndings(" ")}\n{Ui.Text("Логин")} · {item.Login.ReplaceLineEndings(" ")}\nID {item.Title.Id}"
                : "";
        }
        Describe();
        picker.SelectionChanged += (_, _) => Describe();
        var body = new StackPanel { Spacing = 12 };
        body.Children.Add(Label(Ui.Text("Подстановка пароля на сайте"), 16));
        body.Children.Add(Label(origin, 19));
        bool multiple = list && matches.Length > 1;
        if (multiple)
        {
            body.Children.Add(Label(Ui.Text("Расширение получит список логинов. Выберите аккаунт в браузере. Для подстановки будет передан только его пароль."), 14));
            body.Children.Add(Label(string.Join("\n", matches.Select(a => "• " + a)), 14));
        }
        else
        {
            if (matches.Length > 1) body.Children.Add(Labeled(Ui.Text("Логин и пароль"), picker));
            body.Children.Add(account);
        }
        var duration = new ComboBox
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            ItemsSource = new[] { Ui.Text("Один раз"), Ui.Text("До конца сеанса") }, SelectedIndex = 0
        };
        var explanation = Label(Ui.Text("Только текущий запрос. Следующий запрос потребует подтверждения."), 14);
        duration.SelectionChanged += (_, _) => explanation.Text = duration.SelectedIndex == 1
            ? multiple
                ? Ui.Text("До конца сеанса расширение сможет запрашивать пароли перечисленных аккаунтов. Аккаунт по умолчанию подставится автоматически. Для выбора другого нажмите значок Studio в поле логина.")
                : Ui.Text("Если у расширения есть доступ к сайту, оно будет автоматически заполнять форму входа этой записью до блокировки Studio или закрытия браузера.")
            : Ui.Text("Только текущий запрос. Следующий запрос потребует подтверждения.");
        body.Children.Add(Labeled(Ui.Text("Срок доступа"), duration));
        body.Children.Add(explanation);
        body.Children.Add(Label(Ui.Text("Сверьте адрес с открытой вкладкой. Сайт получит доступ к заполненным полям."), 14));
        body.Children.Add(Label($"{peer.Image}\nPID {peer.Pid}", 13));
        BringStudioForward();
        var content = new ScrollViewer { Content = body, MaxHeight = Math.Clamp(Bounds.Height - 190, 260, 540) };
        if (!await ConfirmAction(source, content, "Разрешить", "Отклонить") ||
            picker.SelectedItem is not BrowserAccount selected) return ([], false);
        return (list ? matches : [selected], duration.SelectedIndex == 1);
    }
}
