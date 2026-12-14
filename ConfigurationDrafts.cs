using System.Text.Json;
using Avalonia.Controls;

namespace Skopka.Studio;

// Part of the local vault payload only. No draft data in Library, transfers or tab preferences.
internal sealed record ConfigurationDraft(string Scope, string? File, string Text, byte[] Fingerprint,
    string? Syntax, bool Tree, bool Sops, bool RulesChanged, string[] OpenPaths, int Caret, string? Node,
    string? Edit, bool Rename, int EditCaret, NodeType? EditType = null);

internal sealed partial class Vault
{
    internal ConfigurationDraft? LoadDraft(Guid id) => Read(root =>
        root.TryGetProperty("Drafts", out var drafts) && drafts.ValueKind == JsonValueKind.Object &&
        drafts.TryGetProperty(id.ToString(), out var draft) ? draft.Deserialize<ConfigurationDraft>() : null);

    internal void UpdateDrafts(Dictionary<Guid, ConfigurationDraft?> changes)
    {
        if (changes.Count == 0) return;
        var payload = Read(root => root.Deserialize<Payload>()!);
        var drafts = payload.Drafts ?? [];
        foreach (var (id, value) in changes)
            if (value == null) drafts.Remove(id);
            else drafts[id] = value;
        var key = activeKey!.Recover();
        try
        {
            var next = EncryptPayload(payload with { Drafts = drafts }, key, salt, Header);
            if (!File.ReadAllBytes(path).AsSpan().SequenceEqual(envelope))
                throw new IOException(Ui.Text("Состояние хранилища изменилось."));
            AtomicFile.Write(path, next);
            envelope = next;
        }
        finally { System.Security.Cryptography.CryptographicOperations.ZeroMemory(key); }
    }
}

internal sealed partial class SecretManager
{
    internal ConfigurationDraft? LoadDraft(Guid id) => Session.LoadDraft(id);
    internal void UpdateDrafts(Dictionary<Guid, ConfigurationDraft?> changes) => Session.UpdateDrafts(changes);
}

internal sealed partial class StudioWindow
{
    private sealed record DraftSlot(Guid Id, int Index, bool Active);
    private System.Action? captureDraft;
    private bool TrySaveDrafts()
    {
        try { SaveDrafts(false); return true; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.Cryptography.CryptographicException or JsonException)
        {
            status.Text = Ui.Text("Не удалось сохранить черновики. Сохраните изменения в файл.");
            return false;
        }
    }

    private async Task<bool> ConfirmLockedDrafts()
    {
        var dialog = PinWindow(Ui.Text("Несохранённые изменения"));
        var keep = new Button { Content = Ui.Text("Сохранить черновики"), IsDefault = true };
        var discard = new Button { Content = Ui.Text("Выйти без сохранения") };
        var cancel = new Button { Content = Ui.Text("Отмена"), IsCancel = true };
        keep.Classes.Add("accent");
        discard.Classes.Add("danger");
        keep.Click += (_, _) => dialog.Close("keep");
        discard.Click += (_, _) => dialog.Close("discard");
        cancel.Click += (_, _) => dialog.Close(false);
        dialog.Content = new StackPanel { Margin = new Avalonia.Thickness(24), Spacing = 12, Children = {
            Label(Ui.Text("Для сохранения черновиков разблокируйте хранилище. Исходные файлы не изменятся.")),
            Row(keep, cancel), discard } };
        pinDialog = dialog;
        object? choice;
        try { choice = await dialog.ShowDialog<object?>(this); }
        finally { pinDialog = null; }
        if (pendingSystemLock || choice is not string action) return false;
        if (action == "discard") return true;
        return await ConfirmCredential(Ui.Text("Сохранить черновики"), Ui.Text("Мастер-пароль контейнера"),
            Ui.Text("Сохранить"), MasterInput(), manager.Unlock) && !pendingSystemLock && TrySaveDrafts();
    }

    private void SaveDrafts(bool locking)
    {
        if (!manager.IsOpen) return;
        captureDraft?.Invoke();
        Dictionary<Guid, ConfigurationDraft?> changes = [];
        foreach (var set in AllTabSets)
        foreach (var tab in set.Open.Where(t => !t.Protected))
        {
            if (tab.Dirty || tab.Edit != null)
                changes[tab.Id] = new(set.FileName, tab.File, tab.Text, tab.Fingerprint, tab.Syntax, tab.Tree,
                    tab.Sops, tab.RulesChanged, tab.OpenPaths.ToArray(), tab.Caret, tab.Node, tab.Edit, tab.Rename, tab.EditCaret, tab.EditType);
            else if (tab.Persisted) changes[tab.Id] = null;
        }
        manager.UpdateDrafts(changes);
        foreach (var set in AllTabSets)
        {
            if (locking) set.Closed.Clear();
            if (!set.Open.Any(t => changes.ContainsKey(t.Id))) continue;
            foreach (var tab in set.Open)
            {
                if (!changes.TryGetValue(tab.Id, out var saved)) continue;
                tab.Persisted = saved != null;
                if (locking && saved != null)
                {
                    tab.Protected = true;
                    tab.Text = tab.Baseline = tab.Query = "";
                    tab.Node = tab.Edit = null;
                    tab.OpenPaths.Clear();
                    tab.KeyId = Guid.Empty;
                }
            }
            RememberTabs(set, strict: true);
        }
    }

    private void RemoveDraft(ConfigurationTab tab)
    {
        if (!tab.Persisted) return;
        manager.UpdateDrafts(new() { [tab.Id] = null });
        tab.Persisted = tab.Protected = tab.Restored = false;
        tab.Edit = null;
    }

    private bool OpenDraft(ConfigurationTab tab)
    {
        if (!tab.Protected) return true;
        if (!manager.IsOpen)
        {
            Card(Label(Ui.Text("Зашифрованный черновик"), 20),
                Label(Ui.Text("Разблокируйте хранилище, чтобы продолжить редактирование.")),
                Action(Ui.Text("Разблокировать"), manager.ScreenLocked ? UnlockWithPin : OpenContainer, "accent"));
            return false;
        }
        var draft = manager.LoadDraft(tab.Id);
        if (draft == null || draft.Scope != workspaceTabs.FileName)
        {
            tab.Persisted = tab.Protected = false;
            tab.File = null;
            tab.Fingerprint = [];
            tab.RulesChanged = false;
            status.Text = Ui.Text("Черновик не найден в этом хранилище.");
            return true;
        }
        tab.Text = draft.Text;
        tab.File = draft.File;
        tab.Fingerprint = draft.Fingerprint;
        tab.Syntax = draft.Syntax;
        tab.Tree = draft.Tree;
        tab.Sops = draft.Sops;
        tab.RulesChanged = draft.RulesChanged;
        tab.OpenPaths = new(draft.OpenPaths);
        tab.Caret = draft.Caret;
        tab.Node = draft.Node;
        tab.Edit = draft.Edit;
        tab.EditCaret = draft.EditCaret;
        tab.EditType = draft.EditType;
        tab.Rename = draft.Rename;
        tab.Restored = true;
        tab.Protected = tab.FirstOpen = tab.RequestUnlock = false;
        return true;
    }
}
