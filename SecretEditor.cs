using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Layout;
using System.Globalization;

namespace Skopka.Studio;

internal sealed partial class StudioWindow
{
    private static Control Labeled(string name, Control input)
    {
        AutomationProperties.SetName(input, name);
        return new StackPanel { Spacing = 5, Children = { Label(name, 14), input } };
    }

    private const string GeneratePath = "M2 19L15 6L18 9L5 22Z M12 11L15 8L16 9L13 12Z M7 1L8 4L11 5L8 6L7 9L6 6L3 5L6 4Z M20 1L21 3L23 4L21 5L20 7L19 5L17 4L19 3Z M19 13L20 16L23 17L20 18L19 21L18 18L15 17L18 16Z";

    private static Button RevealButton(TextBox input)
    {
        var eye = SecretIcon(EyePath, Ui.Text("Показать"));
        void Update()
        {
            eye.Content = Glyph(input.RevealPassword ? HiddenPath : EyePath);
            var hint = Ui.Text(input.RevealPassword ? "Скрыть" : "Показать");
            ToolTip.SetTip(eye, hint);
            AutomationProperties.SetName(eye, hint);
        }
        eye.Click += (_, _) => input.RevealPassword = !input.RevealPassword;
        input.PropertyChanged += (_, e) => { if (e.Property == TextBox.RevealPasswordProperty) Update(); };
        return eye;
    }

    private static void InputTools(TextBox input, params Button[] tools)
    {
        foreach (var tool in tools) tool.Width = tool.Height = 30;
        var row = Row(tools);
        row.Spacing = 2;
        row.Margin = new Thickness(0, 0, 3, 0);
        row.VerticalAlignment = VerticalAlignment.Center;
        input.InnerRightContent = row;
    }

    private async Task<string?> GeneratePassword(bool standalone = false)
    {
        var dialog = PinWindow(Ui.Text("Генератор паролей"));
        dialog.Width = 500;
        var length = new NumericUpDown { Minimum = 12, Maximum = 128, Value = 24, Increment = 1,
            FormatString = "0", Width = 104, VerticalAlignment = VerticalAlignment.Center };
        AutomationProperties.SetName(length, Ui.Text("Длина пароля"));
        var lengthLabel = Label(Ui.Text("Длина пароля"));
        lengthLabel.VerticalAlignment = VerticalAlignment.Center;
        CheckBox Option(string name, string sample) => new() { Content = $"{Ui.Text(name)}  {sample}", IsChecked = true };
        var lower = Option("Строчные буквы", "a–z");
        var upper = Option("Заглавные буквы", "A–Z");
        var digits = Option("Цифры", "0–9");
        var symbols = Option("Спецсимволы", "!@#$");
        var exclude = Option("Исключить похожие символы", "0 O o 1 I l");
        var preview = MasterInput();
        preview.IsReadOnly = true;
        preview.TextWrapping = TextWrapping.Wrap;
        preview.MaxHeight = 110;
        AutomationProperties.SetName(preview, Ui.Text("Пароль"));
        var error = ErrorLabel(Ui.Text("Выберите хотя бы одну группу символов."), 14);
        var apply = new Button { Content = Ui.Text(standalone ? "Создать новую запись" : "Применить"), IsDefault = true };
        ToolTip.SetTip(apply, ShortcutTip(apply.Content, "Enter"));
        apply.Classes.Add("accent");
        var again = SecretIcon(GeneratePath, Ui.Text("Сгенерировать ещё"));
        var copy = SecretIcon(CopyPath, Ui.Text("Копировать"));
        var notice = Label("", 14);
        notice.IsVisible = false;
        InputTools(preview, again, RevealButton(preview), copy);
        copy.Click += async (_, _) =>
        {
            if (pendingSystemLock || !manager.IsOpen || string.IsNullOrEmpty(preview.Text)) return;
            try
            {
                var clipboard = dialog.Clipboard ?? throw new InvalidOperationException();
                await secureClipboard.Copy(clipboard, preview.Text);
                SetMessage(notice, Ui.Text("Значение скопировано."));
            }
            catch (Exception) { SetMessage(notice, Ui.Text("Системный буфер обмена недоступен."), error: true); }
            notice.IsVisible = true;
        };
        var cancel = new Button { Content = Ui.Text("Отмена"), IsCancel = true };
        ToolTip.SetTip(cancel, ShortcutTip(cancel.Content, "Esc"));
        void Refresh()
        {
            error.IsVisible = !(lower.IsChecked == true || upper.IsChecked == true || digits.IsChecked == true || symbols.IsChecked == true);
            notice.IsVisible = false;
            apply.IsEnabled = again.IsEnabled = copy.IsEnabled = !error.IsVisible && length.Value is >= 12 and <= 128 &&
                length.Value == decimal.Truncate(length.Value.Value);
            preview.Text = apply.IsEnabled ? SecretGenerator.Password((int)length.Value!.Value, symbols.IsChecked == true,
                lower.IsChecked == true, upper.IsChecked == true, digits.IsChecked == true, exclude.IsChecked == true) : "";
        }
        foreach (var option in new[] { lower, upper, digits, symbols, exclude })
            option.IsCheckedChanged += (_, _) => Refresh();
        length.ValueChanged += (_, _) => Refresh();
        again.Click += (_, _) => Refresh();
        apply.Click += (_, _) => dialog.Close(true);
        cancel.Click += (_, _) => dialog.Close(false);
        dialog.Content = new StackPanel { Margin = new Thickness(24), Spacing = 14, Children = {
            Pair(lengthLabel, length, "*,Auto"), Pair(lower, upper), Pair(digits, symbols), exclude,
            error, preview, notice, Row(apply, cancel) } };
        Refresh();
        pinDialog = dialog;
        try { return await dialog.ShowDialog<bool>(this) && !pendingSystemLock ? preview.Text : null; }
        finally { preview.Text = ""; pinDialog = null; }
    }

    private void EditSecret(StackPanel panel, string projectName, SecretTitle? current, SecretTitle? parent,
        SecretKind type, KeyDraft? key, System.Action cancel, string? generated, Func<Task> close, Action<SecretTitle> onSaved, bool newAsChild = true, Guid? initialFolder = null)
    {
        var heading = Label(current != null ? Ui.Text("Изменить запись") + " · " + KindName(type) : Ui.Text(type switch
        {
            SecretKind.Login => "Новый логин и пароль",
            SecretKind.Token => "Новый токен / API-ключ",
            SecretKind.Ssh => "Новый SSH-ключ",
            SecretKind.Age => "Новый ключ age (SOPS)",
            _ => "Новая защищённая заметка"
        }), 21);
        heading.VerticalAlignment = VerticalAlignment.Center;
        panel.Children.Add(Pair(heading, CloseCardButton(close), "*,Auto"));
        var info = current == null ? new SecretDetails() : manager.Details(current.Id);
        var projects = manager.Projects.ToDictionary(p => p.Id);
        var selectedProjects = projects.Values.Where(p => current == null ? p.Named(projectName) : p.Entries.Contains(current.Id))
            .Select(p => p.Id).ToHashSet();
        var originalProjects = selectedProjects.ToHashSet();
        var folderIndex = new FolderIndex(manager.Folders);
        var folderRow = new StackPanel { Spacing = 8 };
        var folders = new Dictionary<Guid, ComboBox>();
        Guid OriginalFolder(Guid id) => current != null ? folderIndex.FolderFor(id, current.Id) ?? Guid.Empty :
            projects[id].Named(projectName) ? initialFolder ?? Guid.Empty : Guid.Empty;
        Guid Folder(Guid id) => (folders[id].SelectedItem as FolderChoice)?.Id ?? Guid.Empty;
        void UpdateFolders()
        {
            folderRow.Children.Clear();
            folderRow.IsVisible = selectedProjects.Count > 0;
            foreach (var id in selectedProjects)
            {
                if (!folders.TryGetValue(id, out var folder))
                {
                    var options = FolderChoices(folderIndex, id);
                    folder = new ComboBox { HorizontalAlignment = HorizontalAlignment.Stretch, ItemsSource = options,
                        SelectedItem = options.FirstOrDefault(f => f.Id == OriginalFolder(id)) ?? options[0] };
                    folders.Add(id, folder);
                }
                var label = Ui.Text("Папка");
                if (selectedProjects.Count > 1) label += " · " + projects[id].Name;
                AutomationProperties.SetName(folder, label);
                folderRow.Children.Add(Pair(ColorDot(projects[id].Color), Label(label), "Auto,*"));
                folderRow.Children.Add(folder);
            }
        }
        var project = MultiFilter(Ui.Text("Проекты"), Ui.Text("Без проекта"), Ui.Text("Проекты"),
            projects.Keys, selectedProjects, id => projects[id].Name,
            id => Pair(ColorDot(projects[id].Color), Label(projects[id].Name), "Auto,*"),
            UpdateFolders, Ui.Text("Найти проект"));
        UpdateFolders();
        var name = new TextBox { Text = current?.Name ?? key?.FileName, Watermark = Ui.Text("Название записи") };
        var favorite = new CheckBox { Content = Ui.Text("Избранное"), VerticalAlignment = VerticalAlignment.Bottom, IsChecked = info.Favorite };
        ToolTip.SetTip(favorite, ShortcutTip(Ui.Text("Добавить в избранное или убрать из него"), Key.D));
        BindShortcut(favorite, Key.D, () =>
        {
            favorite.IsChecked = favorite.IsChecked != true;
            return Task.CompletedTask;
        });
        var login = new TextBox { Text = info.Login };
        var service = new TextBox { Text = info.Service };
        var purpose = new TextBox { Text = info.Purpose };
        var scopes = new TextBox { Text = info.Scopes };
        var algorithm = new TextBox { Text = info.Algorithm, Watermark = "Ed25519, RSA, ECDSA" };
        var publicKey = new TextBox { Text = info.PublicKey, TextWrapping = TextWrapping.Wrap, MaxHeight = 100 };
        var expires = new TextBox { Text = info.Expires?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), Watermark = "YYYY-MM-DD" };
        var tags = TagEditor(info.Tags, SecretTags.All(manager.TagIndex.Values), out var readTags);
        var originalTags = readTags();
        var note = new TextBox { Text = info.Note, TextWrapping = TextWrapping.Wrap, AcceptsReturn = true, MinHeight = 65, MaxHeight = 150 };
        var secret = MasterInput();
        var otp = new TextBox { IsUndoEnabled = false, Watermark = Ui.Text("Необязательно · ключ Base32") };
        var clearOtp = new CheckBox { Content = Ui.Text("Удалить ключ OTP"),
            IsVisible = type == SecretKind.Login && current != null && manager.HasValue(current.Id, SecretField.TotpKey) };
        clearOtp.IsCheckedChanged += (_, _) => otp.IsEnabled = clearOtp.IsChecked != true;
        var passphrase = MasterInput();
        var privateNote = MasterInput();
        foreach (var box in new[] { secret, privateNote })
        {
            box.AcceptsReturn = true;
            box.TextWrapping = TextWrapping.Wrap;
            box.MaxHeight = 150;
        }
        var clearNote = new CheckBox { Content = Ui.Text("Удалить защищённую заметку"),
            IsVisible = current != null && manager.HasValue(current.Id, SecretField.PrivateNote) };
        var clearPhrase = new CheckBox { Content = Ui.Text("Удалить парольную фразу"),
            IsVisible = current != null && manager.HasValue(current.Id, SecretField.Passphrase) };
        clearNote.IsCheckedChanged += (_, _) => privateNote.IsEnabled = clearNote.IsChecked != true;
        clearPhrase.IsCheckedChanged += (_, _) => passphrase.IsEnabled = clearPhrase.IsChecked != true;
        if (current != null)
        {
            var keep = Ui.Text("Оставьте пустым, чтобы сохранить текущее значение");
            if (type != SecretKind.Login || manager.HasValue(current.Id, SecretField.Value)) secret.Watermark = keep;
            if (clearPhrase.IsVisible) passphrase.Watermark = keep;
            if (clearNote.IsVisible) privateNote.Watermark = keep;
            if (clearOtp.IsVisible) otp.Watermark = keep;
        }
        if (parent != null) panel.Children.Add(Label(Ui.Text(newAsChild ? "Родительская запись" : "Дочерняя запись") + " · " + parent));
        var specific = new StackPanel { Spacing = 12 };
        var loginRow = Labeled(Ui.Text("Логин"), login);
        var serviceRow = Labeled(Ui.Text("Сервис / URL"), service);
        var tokenRow = new StackPanel { Spacing = 12, Children = {
            Labeled(Ui.Text("Назначение"), purpose), Labeled(Ui.Text("Права доступа"), scopes) } };
        var algorithmRow = Labeled(Ui.Text("Алгоритм"), algorithm);
        var publicRow = Labeled(Ui.Text("Публичный ключ"), publicKey);
        var passphraseRow = Labeled(Ui.Text("Парольная фраза"), passphrase);
        var secretLabel = Label("", 14);
        async Task Generate()
        {
            if ((!string.IsNullOrEmpty(secret.Text) || !string.IsNullOrEmpty(publicKey.Text) || !string.IsNullOrEmpty(passphrase.Text))
                && !await ConfirmDiscard(message: Ui.Text("Введённое значение будет заменено. Продолжить?"))) return;
            if (type == SecretKind.Login)
            {
                var password = await GeneratePassword();
                if (password == null || !manager.IsOpen || pendingSystemLock) { SetStatus(""); return; }
                secret.Text = password;
            }
            else secret.Text = SecretGenerator.Token();
            secret.RevealPassword = false;
            SetStatus(Ui.Text("Значение создано. Сохраните запись."));
        }
        var inlineGenerate = SecretIcon(GeneratePath, Ui.Text("Сгенерировать"));
        inlineGenerate.Click += async (_, _) => await RunAction(Generate);
        if (type is SecretKind.Ssh or SecretKind.Age)
        {
            Button Export(bool isPrivate) => SaveKeyButton(type, isPrivate, () => name.Text ?? "",
                () => publicKey.Text ?? "", () => key?.Pair.Private ?? (!string.IsNullOrEmpty(secret.Text)
                    ? secret.Text : manager.ReadValue(current!.Id)),
                () => clearPhrase.IsVisible && clearPhrase.IsChecked != true
                    ? string.IsNullOrEmpty(passphrase.Text) ? manager.ReadValue(current!.Id, SecretField.Passphrase) : passphrase.Text : "");
            InputTools(publicKey, Export(false));
            InputTools(secret, RevealButton(secret), Export(true));
        }
        else InputTools(secret, inlineGenerate, RevealButton(secret));
        InputTools(passphrase, RevealButton(passphrase));
        InputTools(privateNote, RevealButton(privateNote));
        specific.Children.Add(loginRow);
        specific.Children.Add(algorithmRow);
        specific.Children.Add(publicRow);
        specific.Children.Add(new StackPanel { Spacing = 5, Children = { secretLabel, secret } });
        if (type == SecretKind.Login)
        {
            specific.Children.Add(Labeled(Ui.Text("Ключ OTP"), otp));
            specific.Children.Add(clearOtp);
        }
        specific.Children.Add(passphraseRow);
        specific.Children.Add(clearPhrase);
        specific.Children.Add(serviceRow);
        specific.Children.Add(tokenRow);
        inlineGenerate.IsVisible = type is SecretKind.Login or SecretKind.Token;
        var hint = Ui.Text(type == SecretKind.Login ? "Генератор паролей" : "Сгенерировать");
        if (type == SecretKind.Login) BindShortcut(inlineGenerate, Key.G, () => RunAction(Generate));
        ToolTip.SetTip(inlineGenerate, type == SecretKind.Login ? ShortcutTip(hint, Key.G) : hint);
        AutomationProperties.SetName(inlineGenerate, hint);
        loginRow.IsVisible = type == SecretKind.Login;
        serviceRow.IsVisible = type is SecretKind.Token or SecretKind.Login;
        tokenRow.IsVisible = type == SecretKind.Token ||
            type == SecretKind.Login && (info.Purpose.Length > 0 || info.Scopes.Length > 0);
        algorithmRow.IsVisible = type == SecretKind.Ssh;
        passphraseRow.IsVisible = clearPhrase.IsVisible;
        publicRow.IsVisible = type is SecretKind.Ssh or SecretKind.Age;
        secret.MinHeight = type is SecretKind.Ssh or SecretKind.Note ? 88 : 34;
        secretLabel.Text = ValueName(type);
        AutomationProperties.SetName(secret, secretLabel.Text);
        TextBox[] inputs = [name, login, service, purpose, scopes, algorithm, publicKey, expires, note,
            secret, otp, passphrase, privateNote];
        var initial = inputs.Select(box => box.Text ?? "").ToArray();
        hasChanges = () => readTags() != originalTags || !selectedProjects.SetEquals(originalProjects) ||
            selectedProjects.Any(id => Folder(id) != OriginalFolder(id)) ||
            favorite.IsChecked != info.Favorite || clearNote.IsChecked == true || clearPhrase.IsChecked == true || clearOtp.IsChecked == true ||
            inputs.Where((box, i) => (box.Text ?? "") != initial[i]).Any();
        if (key != null)
        {
            algorithm.Text = key.Algorithm;
            publicKey.Text = key.Pair.Public;
            secret.MinHeight = 34;
            secret.Text = Mask;
            secret.PropertyChanged += (_, change) =>
            {
                if (change.Property == TextBox.RevealPasswordProperty)
                    secret.Text = secret.RevealPassword ? key.Pair.Private : Mask;
            };
            algorithm.IsReadOnly = publicKey.IsReadOnly = secret.IsReadOnly = true;
        }
        if (generated != null) secret.Text = generated;
        void Clear()
        {
            hasChanges = null;
            secret.Text = otp.Text = passphrase.Text = privateNote.Text = "";
        }
        var saveError = ErrorLabel("", 14);
        saveError.IsVisible = false;
        void Save()
        {
            saveError.IsVisible = false;
            SecretTitle saved;
            try { saved = SaveEntry(); }
            catch (Exception ex)
            {
                saveError.Text = ex switch
                {
                    InvalidOperationException or InvalidDataException => ex.Message,
                    UnauthorizedAccessException => Ui.Text("Не удалось сохранить запись. Проверьте права на запись в папку хранилища."),
                    IOException when OperatingSystem.IsWindows() && (ex.HResult & 0xffff) is 32 or 33 =>
                        Ui.Text("Не удалось сохранить запись. Файл занят другой программой. Закройте её и повторите попытку."),
                    IOException => Ui.Text("Не удалось сохранить запись.") + " " + ex.Message,
                    System.Security.Cryptography.CryptographicException => Ui.Text("Не удалось зашифровать запись. Проверьте доступ к хранилищу."),
                    _ => Ui.Text("Не удалось сохранить запись.")
                };
                saveError.IsVisible = true;
                SetStatus("");
                Avalonia.Threading.Dispatcher.UIThread.Post(() => saveError.BringIntoView(), Avalonia.Threading.DispatcherPriority.Loaded);
                return;
            }
            Clear();
            onSaved(saved);
        }
        SecretTitle SaveEntry()
        {
            DateOnly? expiry = null;
            if (!string.IsNullOrWhiteSpace(expires.Text))
            {
                if (!DateOnly.TryParseExact(expires.Text.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
                    throw new InvalidOperationException(Ui.Text("Укажите дату в формате ГГГГ-ММ-ДД."));
                expiry = date;
            }
            var chosen = selectedProjects.Select(id => projects[id]).ToArray();
            var primary = chosen.FirstOrDefault(p => p.Named(projectName)) ?? chosen.FirstOrDefault();
            var title = new SecretTitle(current?.Id ?? Guid.Empty, primary?.Name ?? "", name.Text ?? "", type);
            string Input(TextBox box, SecretField field, bool clear = false)
            {
                if (clear) return "";
                if (string.IsNullOrEmpty(box.Text) && current != null) return manager.ReadValue(current.Id, field);
                return box.Text ?? "";
            }
            var details = new SecretDetails
            {
                Login = loginRow.IsVisible ? login.Text ?? "" : "",
                Service = serviceRow.IsVisible ? service.Text ?? "" : "",
                Purpose = tokenRow.IsVisible ? purpose.Text ?? "" : "",
                Scopes = tokenRow.IsVisible ? scopes.Text ?? "" : "",
                Algorithm = algorithmRow.IsVisible ? algorithm.Text ?? "" : "",
                PublicKey = key?.Pair.Public ?? (publicRow.IsVisible ? publicKey.Text ?? "" : ""),
                Note = note.Text ?? "", Tags = readTags(), Favorite = favorite.IsChecked == true, Expires = expiry
            };
            var entry = new ProjectSecret(title, key?.Pair.Private ?? Input(secret, SecretField.Value))
            {
                Details = details,
                TotpKey = Input(otp, SecretField.TotpKey, type != SecretKind.Login || clearOtp.IsChecked == true),
                Passphrase = Input(passphrase, SecretField.Passphrase, type != SecretKind.Ssh || clearPhrase.IsChecked == true),
                PrivateNote = Input(privateNote, SecretField.PrivateNote, clearNote.IsChecked == true)
            };
            Guid[] links = current != null ? manager.Related(current.Id) : parent == null ? [] : [parent.Id];
            return manager.SaveEntry(entry, links, newAsChild, locations: selectedProjects.ToDictionary(id => id, Folder));
        }
        Task SaveRecord() { Save(); return Task.CompletedTask; }
        var save = Action(Ui.Text(parent == null ? "Сохранить запись" : "Сохранить и связать"), SaveRecord, "accent");
        ToolTip.SetTip(save, ShortcutTip(save.Content, Key.S));
        BindShortcut(save, Key.S, () => RunAction(SaveRecord));
        Control[] form = [Pair(Labeled(Ui.Text("Название записи"), name), favorite, "*,Auto"), specific, Labeled(Ui.Text("Проекты"), project), folderRow,
            Labeled(Ui.Text("Действует до"), expires), tags,
            Labeled(Ui.Text("Заметка"), note), Labeled(Ui.Text("Защищённая заметка"), privateNote), clearNote,
            Row(save,
                Action(Ui.Text("Отмена"), async () =>
                {
                    if (hasChanges?.Invoke() == true && !await ConfirmDiscard()) return;
                    Clear();
                    cancel();
                })), saveError];
        foreach (var control in form) panel.Children.Add(control);
        Avalonia.Threading.Dispatcher.UIThread.Post(() => { name.Focus(); if (key?.FileName != null) name.SelectAll(); }, Avalonia.Threading.DispatcherPriority.Input);
    }
}
