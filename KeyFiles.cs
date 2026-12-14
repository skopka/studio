using Avalonia;
using Avalonia.Controls;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using System.Security.Cryptography;
using System.Text;

namespace Skopka.Studio;

internal sealed partial class StudioWindow
{
    internal Func<string, string?, Task<string?>>? KeyFilePicker { get; init; }

    private async Task<string?> PickKeyFile(string title, string? suggestedName = null)
    {
        if (KeyFilePicker != null) return await KeyFilePicker(title, suggestedName);
        if (suggestedName == null) return await Pick(title, ["*"], rememberFolder: false);
        var file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = title, SuggestedFileName = suggestedName, ShowOverwritePrompt = false
        });
        return file?.TryGetLocalPath();
    }

    private async Task<string?> KeyPassword()
    {
        var dialog = PinWindow(Ui.Text("Сохранить приватный ключ"));
        var protect = new CheckBox { Content = Ui.Text("Защитить паролем"), IsChecked = true };
        var first = MasterInput();
        var repeat = MasterInput();
        InputTools(first, RevealButton(first));
        InputTools(repeat, RevealButton(repeat));
        var fields = new StackPanel { Spacing = 12, Children = {
            Labeled(Ui.Text("Пароль файла ключа"), first), Labeled(Ui.Text("Повторите пароль"), repeat) } };
        var warning = Label(Ui.Text("Любой, у кого есть доступ к файлу, сможет использовать приватный ключ."));
        warning.IsVisible = false;
        var error = Label(Ui.Text("Пароли должны совпадать."), 14);
        error.IsVisible = false;
        var save = new Button { Content = Ui.Text("Сохранить"), IsDefault = true, IsEnabled = false };
        save.Classes.Add("accent");
        var cancel = new Button { Content = Ui.Text("Отмена"), IsCancel = true };
        void Update()
        {
            var enabled = protect.IsChecked == true;
            fields.IsVisible = enabled;
            warning.IsVisible = !enabled;
            error.IsVisible = enabled && !string.IsNullOrEmpty(repeat.Text) && repeat.Text != first.Text;
            save.IsEnabled = !enabled || !string.IsNullOrWhiteSpace(first.Text) && first.Text == repeat.Text;
            save.Content = Ui.Text(enabled ? "Сохранить" : "Сохранить без пароля");
        }
        protect.IsCheckedChanged += (_, _) => { Update(); if (fields.IsVisible) first.Focus(); };
        first.TextChanged += (_, _) => Update();
        repeat.TextChanged += (_, _) => Update();
        save.Click += (_, _) => { Update(); if (save.IsEnabled) dialog.Close(true); };
        cancel.Click += (_, _) => dialog.Close(false);
        dialog.Content = new StackPanel { Margin = new Thickness(24), Spacing = 14,
            Children = { protect, fields, warning, error, Row(save, cancel) } };
        dialog.Opened += (_, _) => Dispatcher.UIThread.Post(() => first.Focus(), DispatcherPriority.Input);
        pinDialog = dialog;
        try
        {
            if (!await dialog.ShowDialog<bool>(this) || pendingSystemLock) return null;
            return protect.IsChecked == true ? first.Text : "";
        }
        finally { first.Text = repeat.Text = ""; pinDialog = null; }
    }

    private Button SaveKeyButton(SecretKind kind, bool isPrivate, Func<string> name,
        Func<string> readPublic, Func<string> readPrivate, Func<string>? readPhrase = null, bool fromAgent = false)
    {
        bool Allowed() => !pendingSystemLock && (manager.IsOpen || fromAgent && !isPrivate && section == agentNav);
        var title = Ui.Text(isPrivate ? "Сохранить приватный ключ" : "Сохранить публичный ключ");
        var save = SecretIcon("M10.5 2H13.5V12L17 8.5L19 10.5L12 17.5L5 10.5L7 8.5L10.5 12Z M3 15H5V20H19V15H21V22H3Z", title);
        save.Click += async (_, _) => await RunAction(async () =>
        {
            status.Text = "";
            var password = isPrivate ? await KeyPassword() : "";
            if (password == null || !Allowed()) return;
            var stem = string.Concat(name().Trim().Split(Path.GetInvalidFileNameChars())).Trim('.');
            if (string.IsNullOrWhiteSpace(stem)) stem = kind == SecretKind.Ssh ? "id_ssh" : "age-key";
            var suffix = !isPrivate ? ".pub" : kind == SecretKind.Ssh ? "" : password.Length == 0 ? ".txt" : ".age";
            var path = await PickKeyFile(title, stem + suffix);
            if (path == null || !Allowed()) return;
            if (File.Exists(path)) throw new IOException(Ui.Text("Файл уже существует. Выберите новое имя."));
            try
            {
                var value = isPrivate ? readPrivate() : readPublic();
                if ((!isPrivate && string.IsNullOrWhiteSpace(value)) || (isPrivate && kind == SecretKind.Ssh))
                {
                    var bytes = Encoding.UTF8.GetBytes(isPrivate ? value : readPrivate());
                    try
                    {
                        var pair = await SecretGenerator.Import(bytes, kind, readPhrase?.Invoke() is { Length: > 0 } phrase ? phrase : null);
                        if (pair == null) throw new FormatException();
                        value = isPrivate ? pair.Pair.Private : pair.Pair.Public;
                    }
                    finally { CryptographicOperations.ZeroMemory(bytes); }
                }
                if (!Allowed()) return;
                if (password.Length > 0) value = await SecretGenerator.ProtectPrivateKey(kind, value, password);
                if (!Allowed()) return;
                SecretGenerator.WriteKey(path, value, isPrivate);
                status.Text = Ui.Text("Ключ сохранён в файл.");
            }
            catch (InvalidDataException) { throw; }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            { throw new InvalidOperationException(Ui.Text("Не удалось сохранить ключ. Проверьте формат ключа и права на запись.")); }
        });
        return save;
    }
}
