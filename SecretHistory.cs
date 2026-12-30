using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;

namespace Skopka.Studio;

// A flat snapshot cannot recursively contain older versions or project memberships.
internal sealed record SecretRevision(Guid Id, DateTimeOffset SavedAt, string Name, SecretDetails Details,
    string Value, string Passphrase, string PrivateNote)
{
    internal const int Limit = 10;
    public SecretKind? Kind { get; init; }
    public string[] Fields { get; init; } = [];
    public string TotpKey { get; init; } = "";
    public override string ToString() => SavedAt.ToString("u");

    internal static SecretRevision Capture(ProjectSecret entry, DateTimeOffset now) =>
        new(Guid.NewGuid(), entry.Details.Updated ?? entry.Details.Created ?? now, entry.Title.Name, entry.Details, entry.Value, entry.Passphrase, entry.PrivateNote)
        { Kind = entry.Title.Kind, TotpKey = entry.TotpKey };

    internal static ProjectSecret Track(ProjectSecret current, ProjectSecret next, DateTimeOffset now, bool restoring = false)
    {
        var prior = Capture(current, now);
        prior = prior with { Fields = prior.Changes(next).ToArray() };
        bool changed = restoring || prior.Fields.Length > 0;
        // Older vaults omitted the type because an entry could never change it.
        var history = current.History;
        if (current.Title.Kind != next.Title.Kind)
            history = history.Select(h => h.Kind == null ? h with { Kind = current.Title.Kind } : h).ToArray();
        return next with
        {
            History = changed ? history.Prepend(prior).Take(Limit).ToArray() : history,
            Details = !changed && next.Title.Project == current.Title.Project ? current.Details : next.Details
        };
    }

    internal ProjectSecret Apply(SecretTitle current) => new(current with { Name = Name, Kind = Kind ?? current.Kind }, Value)
        { Details = Details, Passphrase = Passphrase, PrivateNote = PrivateNote, TotpKey = TotpKey };

    internal IEnumerable<string> Changes(ProjectSecret next) =>
        Compare(Kind != next.Title.Kind, Name != next.Title.Name, Value != next.Value, Passphrase != next.Passphrase,
            PrivateNote != next.PrivateNote, TotpKey != next.TotpKey, Details, next.Details);

    internal static IEnumerable<string> Compare(bool typeChanged, bool renamed, bool value, bool phrase, bool note, bool otp, SecretDetails previous, SecretDetails d)
    {
        if (typeChanged) yield return "Тип";
        if (renamed) yield return "Название";
        if (value) yield return "Value";
        if (otp) yield return "Ключ OTP";
        if (phrase) yield return "Парольная фраза";
        if (note) yield return "Защищённая заметка";
        if (previous.Login != d.Login) yield return "Логин";
        if (previous.Service != d.Service) yield return "Сервис / URL";
        if (previous.Purpose != d.Purpose) yield return "Назначение";
        if (previous.Scopes != d.Scopes) yield return "Права доступа";
        if (previous.Algorithm != d.Algorithm) yield return "Алгоритм";
        if (previous.PublicKey != d.PublicKey) yield return "Публичный ключ";
        if (previous.Note != d.Note) yield return "Заметка";
        if (previous.Tags != d.Tags) yield return "Теги";
        if (previous.Favorite != d.Favorite) yield return "Избранное";
        if (previous.Expires != d.Expires) yield return "Действует до";
    }
}

internal sealed record RevisionInfo(Guid Id, DateTimeOffset SavedAt, string[] Fields)
{
    public override string ToString() => SavedAt.LocalDateTime.ToString("dd.MM.yyyy HH:mm:ss");
}

internal sealed partial class Vault
{
    internal RevisionInfo[] History(Guid id) => Read(root =>
    {
        if (!Entry(root, id).TryGetProperty("History", out var history)) return Array.Empty<RevisionInfo>();
        // Read only the change summary. Protected fields are fetched on demand.
        return history.EnumerateArray().Select(e =>
        {
            var revision = e.Deserialize<RevisionInfo>()!;
            var details = e.GetProperty("Details");
            return details.TryGetProperty("Updated", out var date) && date.ValueKind == JsonValueKind.String
                ? revision with { SavedAt = date.GetDateTimeOffset() } : revision;
        }).ToArray();
    });

    internal string[] Differences(Guid id, Guid revision) => Read(root =>
    {
        var current = Entry(root, id);
        var old = current.GetProperty("History").EnumerateArray().Single(e => e.GetProperty("Id").GetGuid() == revision);
        // Compare protected fields directly in the decrypted document without creating managed strings.
        bool Changed(string key) => !JsonElement.DeepEquals(current.GetProperty(key), old.GetProperty(key));
        var renamed = !JsonElement.DeepEquals(current.GetProperty("Title").GetProperty("Name"), old.GetProperty("Name"));
        var typeChanged = old.TryGetProperty("Kind", out var kind) && kind.ValueKind == JsonValueKind.Number &&
            kind.GetInt32() != current.GetProperty("Title").GetProperty("Kind").GetInt32();
        return SecretRevision.Compare(typeChanged, renamed, Changed("Value"), Changed("Passphrase"), Changed("PrivateNote"),
            HasOtp(current) != HasOtp(old) || (HasOtp(old) && Changed(nameof(ProjectSecret.TotpKey))),
            old.GetProperty("Details").Deserialize<SecretDetails>()!, current.GetProperty("Details").Deserialize<SecretDetails>()!).ToArray();
    });

    internal T ReadRevision<T>(Guid id, Guid revision, Func<JsonElement, T> select) =>
        Read(root => select(Entry(root, id).GetProperty("History").EnumerateArray()
            .Single(e => e.GetProperty("Id").GetGuid() == revision)));
}

internal sealed partial class SecretManager
{
    public string[] Differences(Guid id, Guid revision) => Session.Differences(id, revision);
    public RevisionInfo[] History(Guid id) => Session.History(id);
    public string HistoricalValue(Guid id, Guid revision, SecretField field) =>
        Session.ReadRevision(id, revision, e => Vault.FieldValue(e, field));

    public (string Name, SecretKind? Kind, SecretDetails Details, bool HasValue, bool Phrase, bool Note, bool Otp) RevisionMetadata(Guid id, Guid revision) =>
        Session.ReadRevision(id, revision, e => (e.GetProperty("Name").GetString()!,
            e.TryGetProperty("Kind", out var kind) ? kind.Deserialize<SecretKind?>() : null,
            e.GetProperty("Details").Deserialize<SecretDetails>()!, !e.GetProperty("Value").ValueEquals(""),
            !e.GetProperty("Passphrase").ValueEquals(""), !e.GetProperty("PrivateNote").ValueEquals(""), Vault.HasOtp(e)));

    public SecretTitle RestoreRevision(Guid id, Guid revision)
    {
        var title = AllTitles.Single(t => t.Id == id);
        var old = Session.ReadRevision(id, revision, e => e.Deserialize<SecretRevision>()!);
        return SaveEntry(old.Apply(title), Related(id), restoring: true);
    }

    public void DeleteHistory(Guid id, Guid? revision = null)
    {
        var library = Session.Library;
        var entry = library.Secrets.Single(e => e.Title.Id == id);
        var kept = entry.History.Where(h => revision.HasValue && h.Id != revision.Value).ToArray();
        Session.Save(library with { Secrets = library.Secrets.Select(e => e == entry ? e with { History = kept } : e).ToArray() });
    }
}

internal sealed partial class StudioWindow
{
    private const string HistoryPath = "M12 2A10 10 0 1 1 2.5 15H4.6A8 8 0 1 0 5 8H8L4 12L0 8H2.8A10 10 0 0 1 12 2Z M11 6H13V12L17 14.5L16 16.2L11 13Z";

    private async Task Restore(SecretTitle title, RevisionInfo version, bool fromAgent)
    {
        if (!await ConfirmDiscard(message: Ui.Text("Восстановить поля записи? Текущее содержимое останется в истории. Проекты и связи сохранятся."),
            title: Ui.Text("Восстановить")) || !manager.IsOpen) return;
        var restored = manager.RestoreRevision(title.Id, version.Id);
        if (fromAgent) ShowAgent();
        else RefreshSecretList(restored);
        SetStatus(Ui.Text("Версия восстановлена."));
    }

    private async Task ShowHistory(StackPanel panel, SecretTitle title, System.Action back, bool fromAgent)
    {
        if (!manager.IsOpen || pendingSystemLock) return;
        SetStatus("");
        var versions = manager.History(title.Id);
        var dialog = PinWindow(Ui.Text("История изменений"));
        dialog.Width = 530;
        var updated = manager.Details(title.Id).Updated?.LocalDateTime.ToString("dd.MM.yyyy HH:mm:ss");
        var current = updated == null ? Ui.Text("Текущая") : $"{updated} · {Ui.Text("Текущая")}";
        var picker = new ComboBox { ItemsSource = versions.Select(v => v.ToString()).Prepend(current).ToArray(),
            SelectedIndex = 0, HorizontalAlignment = HorizontalAlignment.Stretch };
        var view = DialogButton(Ui.Text("Просмотреть"), "accent");
        var clear = DialogButton(Ui.Text("Очистить историю"), "danger");
        clear.IsEnabled = versions.Length > 0;
        var cancel = DialogButton(Ui.Text("Отмена"));
        cancel.IsCancel = true;
        cancel.Click += (_, _) => dialog.Close(false);
        bool clearing = false;
        view.Click += (_, _) => dialog.Close(true);
        clear.Click += (_, _) => { clearing = true; dialog.Close(true); };
        dialog.Content = new StackPanel { Margin = new Thickness(24), Spacing = 16, Children = {
            Label(title.Name, 19), Labeled(Ui.Text("Версия"), picker), Pair(Pair(view, clear), cancel, "*,100") } };
        pinDialog = dialog;
        try { if (!await dialog.ShowDialog<bool>(this) || pendingSystemLock || !manager.IsOpen) return; }
        finally { pinDialog = null; }
        if (clearing)
        {
            if (await ConfirmDiscard(message: Ui.Text("Удалить все предыдущие версии этой записи? Текущая версия сохранится."),
                title: Ui.Text("Очистить историю")) && manager.IsOpen)
            {
                manager.DeleteHistory(title.Id);
                back();
            }
            return;
        }
        if (picker.SelectedIndex <= 0) { back(); return; }
        var version = versions[picker.SelectedIndex - 1];
        var old = manager.RevisionMetadata(title.Id, version.Id);
        var previous = title with { Name = old.Name, Kind = old.Kind ?? title.Kind };
        var fields = manager.Differences(title.Id, version.Id).Select(f => f == "Value" ? ValueName(previous.Kind) : Ui.Text(f)).ToArray();
        panel.Children.Clear();
        if (!fromAgent) returnToCard = back;
        var returnButton = new HyperlinkButton
        {
            Content = Ui.Text("Текущая версия"), FontSize = 19, Padding = new Thickness(0),
            HorizontalAlignment = HorizontalAlignment.Left,
            Cursor = new Avalonia.Input.Cursor(Avalonia.Input.StandardCursorType.Hand)
        };
        Task ReturnToCurrent() => RunAction(() =>
        {
            back();
            SetStatus("");
            return Task.CompletedTask;
        });
        returnButton.Click += async (_, _) => await ReturnToCurrent();
        ToolTip.SetTip(returnButton, ShortcutTip(returnButton.Content, "Esc"));
        BindShortcut(returnButton, Avalonia.Input.Key.Escape, ReturnToCurrent, Avalonia.Input.KeyModifiers.None);
        panel.Children.Add(returnButton);
        var date = Label((old.Details.Favorite ? "★  " : "") + string.Format(Ui.Text("Версия от {0}"), version), 16);
        Paint(date, TextBlock.ForegroundProperty, "AccentInk");
        panel.Children.Add(date);
        panel.Children.Add(Label(fields.Length == 0 ? Ui.Text("Совпадает с текущей версией") :
            Ui.Text("Отличия от текущей версии") + " · " + string.Join(", ", fields), 14));
        if (previous.Kind != title.Kind) panel.Children.Add(Label(KindName(previous.Kind), 16));
        SecretFields(panel, previous, old.Details, EntryFields(previous, old.Details, old.HasValue, old.Phrase, old.Note, old.Otp), version.Id);
        ProjectField(panel, title);
        var restore = Action(Ui.Text("Восстановить"), () => Restore(title, version, fromAgent), "accent");
        var delete = Action(Ui.Text("Удалить версию"), async () =>
        {
            if (await ConfirmDiscard(message: Ui.Text("Удалить выбранную версию без возможности восстановления?"),
                title: Ui.Text("Удалить версию")) && manager.IsOpen)
            {
                manager.DeleteHistory(title.Id, version.Id);
                back();
            }
        }, "danger");
        panel.Children.Add(Row(restore, delete));
        EntryDates(panel, old.Details);
        work.Offset = default;
    }
}
