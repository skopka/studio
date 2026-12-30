using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Platform.Storage;
using Avalonia.Layout;

namespace Skopka.Studio;

internal sealed partial class StudioWindow
{
    private static readonly FilePickerFileType ArchiveType = new("Skopka Studio · JSON · YAML · CSV · KDBX · .env · SOPS · ZIP")
        { Patterns = ["*.skopka", "*.json", "*.yaml", "*.yml", "*.csv", "*.kdbx", "*.env", ".env", ".env.*", "*.zip"] };

    private StackPanel TransferButtons() => Row(
        Action(Ui.Text("Экспорт"), () => StartTransfer(ExportDialog)),
        Action(Ui.Text("Импорт"), () => StartTransfer(ImportDialog)));

    private async Task StartTransfer(Func<Task> showDialog)
    {
        if (!manager.IsOpen)
        {
            if (manager.CanResumeVault) await UnlockWithPin();
            else if (manager.Exists) await OpenContainer();
            else await CreateContainer(false);
        }
        if (manager.IsOpen && !pendingSystemLock) await showDialog();
    }

    private async Task TransferDialog(string title, string action, bool importing, StackPanel fields, Func<Window, Task<string?>> run)
    {
        var dialog = PinWindow(title);
        dialog.Width = 620;
        var error = ErrorLabel("");
        error.IsVisible = false;
        var submit = new Button { Content = action, IsDefault = true };
        submit.Classes.Add("accent");
        var cancel = new Button { Content = Ui.Text("Отмена"), IsCancel = true };
        cancel.Click += (_, _) => dialog.Close(false);
        dialog.Content = new StackPanel { Margin = new Thickness(24), Spacing = 16, Children = {
            new ScrollViewer { MaxHeight = Math.Clamp(Height - 190, 260, 530), Content = fields },
            error, Row(submit, cancel) } };
        string? message = null;
        submit.Click += async (_, _) =>
        {
            if (pendingSystemLock || !manager.IsOpen || !submit.IsEnabled) return;
            error.IsVisible = false;
            fields.IsEnabled = submit.IsEnabled = false;
            try
            {
                message = await run(dialog);
                if (message != null && dialog.IsVisible) dialog.Close(true);
            }
            catch (Exception ex)
            {
                error.Text = ex is IOException or InvalidOperationException or UnauthorizedAccessException or InvalidDataException
                    ? ex.Message : Ui.Text("Операция завершилась ошибкой.");
                error.IsVisible = true;
            }
            finally
            {
                fields.IsEnabled = submit.IsEnabled = true;
                if (pendingSystemLock && dialog.IsVisible) dialog.Close(false);
            }
        };
        pinDialog = dialog;
        bool saved;
        try { saved = await dialog.ShowDialog<bool>(this); }
        finally { pinDialog = null; SetStatus(""); }
        if (!saved || pendingSystemLock) return;
        if (importing)
        {
            if (section == secretsNav && manager.IsOpen)
            {
                RefreshSecretList();
                if (position < 0) RememberPage();
            }
            else AfterAuthentication();
        }
        SetStatus(message ?? "");
    }

    private Task ExportDialog() => ExportDialog(null);

    private Task ExportDialog(SecretTitle? only)
    {
        static ToggleSwitch Switch(string label)
        {
            var toggle = new ToggleSwitch { IsChecked = false, OnContent = Ui.Text("Вкл."), OffContent = Ui.Text("Выкл.") };
            AutomationProperties.SetName(toggle, label);
            return toggle;
        }
        var selectionLabel = Ui.Text("Выбранные проекты");
        var relatedLabel = Ui.Text("Добавить связанные записи из других проектов (один уровень)");
        var historyLabel = Ui.Text("Включить историю изменений");
        var history = Switch(historyLabel);
        var some = Switch(selectionLabel);
        var related = Switch(relatedLabel);
        var choices = new StackPanel { Spacing = 4 };
        var active = manager.CurrentProject;
        foreach (var project in manager.Projects.Prepend(new StudioProject(Guid.Empty, Ui.Text("Без проекта"), Color: "#94A3B8")))
        {
            var choice = new CheckBox { Content = Pair(ColorDot(project.Color), Label(project.Name), "Auto,*"),
                Tag = project.Id, IsChecked = project.Id == active?.Id };
            AutomationProperties.SetName(choice, project.Name);
            choices.Children.Add(choice);
        }
        var options = new StackPanel { IsVisible = false, Spacing = 12, Children =
        {
            ProjectSearch(choices.Children.Select(c => (AutomationProperties.GetName(c) ?? "", c))),
            new ScrollViewer { Content = choices, MaxHeight = 210 }, SettingRow(relatedLabel, related)
        }};
        var all = Label(Ui.Text("Все проекты и записи"), 14);
        all.Classes.Add("secondary");
        some.IsCheckedChanged += (_, _) =>
        {
            options.IsVisible = some.IsChecked == true;
            all.IsVisible = !options.IsVisible;
        };
        var formats = Enum.GetValues<TransferFormat>();
        var format = new ComboBox { ItemsSource = formats.Select(f => f.Name()).ToArray(), SelectedIndex = 0,
            HorizontalAlignment = HorizontalAlignment.Stretch };
        var keys = manager.AgeKeys;
        var age = new ComboBox { ItemsSource = keys, SelectedIndex = keys.Length == 1 ? 0 : -1,
            HorizontalAlignment = HorizontalAlignment.Stretch };
        var ageRow = Labeled(Ui.Text("Ключ age для шифрования"), age);
        var zipLabel = Ui.Text("Защитить ZIP-архив паролем");
        var zip = Switch(zipLabel);
        zip.IsChecked = true;
        var zipRow = SettingRow(zipLabel, zip);
        var historyRow = SettingRow(historyLabel, history);
        var scope = new StackPanel { Spacing = 12, IsVisible = only == null, Children = {
            SettingRow(selectionLabel, some), all, options } };
        var total = Label("", 14);
        scope.Children.Add(total);
        void CountExport()
        {
            if (only != null || !manager.IsOpen) return;
            Guid[]? ids = some.IsChecked == true ? choices.Children.OfType<CheckBox>()
                .Where(c => c.IsChecked == true).Select(c => (Guid)c.Tag!).ToArray() : null;
            int count = ids is { Length: 0 } ? 0 : manager.ExportCount(ids, related.IsChecked == true);
            total.Text = string.Format(Ui.Text("Всего записей для экспорта: {0}"), count);
        }
        foreach (var c in choices.Children.OfType<CheckBox>()) c.IsCheckedChanged += (_, _) => CountExport();
        some.IsCheckedChanged += (_, _) => CountExport();
        related.IsCheckedChanged += (_, _) => CountExport();
        CountExport();
        var description = Label("", 14);
        var warning = Label(Ui.Text("Без защиты пароли, заметки и приватные ключи будут доступны всем, кто получит файл."), 14);
        Paint(warning, TextBlock.ForegroundProperty, "DangerInk");
        void Update()
        {
            bool native = format.SelectedIndex == 0;
            historyRow.IsVisible = native;
            var current = formats[format.SelectedIndex];
            ageRow.IsVisible = current == TransferFormat.Sops;
            zipRow.IsVisible = current is not (TransferFormat.Studio or TransferFormat.KeePass or TransferFormat.Sops);
            warning.IsVisible = zipRow.IsVisible && zip.IsChecked != true;
            description.Text = native ? Ui.Text(only == null
                ? "В файл войдут секреты, описания проектов и пути SOPS. Содержимое файлов SOPS, PIN и мастер-пароль в экспорт не входят."
                : "Одна запись с её проектами. Без других записей, связей и путей SOPS.")
                : Ui.Text("Только текущие значения и основной проект. Без истории, связей, дополнительных проектов и путей SOPS.") +
                    (format.SelectedIndex == (int)TransferFormat.Bitwarden
                        ? " " + Ui.Text("Ключи и токены сохранятся как защищённые заметки со скрытыми полями.") : "");
            if (current == TransferFormat.Env)
                description.Text = Ui.Text("Только имена и значения. Недопустимые символы имени заменяются на подчёркивания. Для имён без латиницы и цифр используется SECRET_ и идентификатор.");
            if (current == TransferFormat.KeePass)
                description.Text += " " + Ui.Text("База KeePass защищается отдельным паролем.");
            if (current == TransferFormat.Sops)
                description.Text += " " + Ui.Text(keys.Length == 0 ? "Добавьте ключ age в выбранный проект." :
                    "Для открытия потребуется приватный ключ age. Сохраните его отдельно.");
            if (!native) description.Text += " " + Ui.Text("Ключи OTP переносятся только в архиве Studio (.skopka).");
        }
        format.SelectionChanged += (_, _) => Update();
        zip.IsCheckedChanged += (_, _) => Update();
        Update();
        var fields = new StackPanel { Spacing = 14 };
        if (only != null) fields.Children.Add(Label(only.ToString(), 18));
        fields.Children.Add(Labeled(Ui.Text("Формат экспорта"), format));
        foreach (var control in new Control[] { description, ageRow, scope, historyRow, zipRow, warning }) fields.Children.Add(control);
        return TransferDialog(Ui.Text("Экспорт хранилища"), Ui.Text("Экспортировать…"), false, fields, async dialog =>
        {
            Guid[]? ids = some.IsChecked != true ? null : choices.Children.OfType<CheckBox>()
                .Where(c => c.IsChecked == true).Select(c => (Guid)c.Tag!).ToArray();
            if (ids is { Length: 0 }) throw new InvalidOperationException(Ui.Text("Выберите хотя бы один проект."));
            var selected = formats[format.SelectedIndex];
            if (selected == TransferFormat.Sops && age.SelectedItem == null)
                throw new InvalidOperationException(Ui.Text("Выберите ключ age"));
            bool useZip = zipRow.IsVisible && zip.IsChecked == true;
            bool protectedFile = !zipRow.IsVisible || useZip;
            var ext = useZip ? "zip" : selected.Extension();
            if (!protectedFile && !await ConfirmDiscard(dialog, warning.Text + " " + Ui.Text("Сохранить без шифрования?"), Ui.Text("Экспорт без защиты"))) return null;
            var file = await dialog.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
            {
                Title = Ui.Text("Экспорт хранилища"), DefaultExtension = ext,
                SuggestedFileName = $"studio-{DateTime.Now:yyyyMMdd-HHmmss}.{ext}",
                FileTypeChoices = [new FilePickerFileType(selected.Name() + (ext == "zip" ? " · ZIP AES-256" : "")) { Patterns = ["*." + ext] }], ShowOverwritePrompt = true
            });
            if (file == null || pendingSystemLock || !dialog.IsVisible) return null;
            var destination = file.TryGetLocalPath() ?? throw new InvalidOperationException(Ui.Text("Выберите локальный файл."));
            if (File.Exists(destination)) throw new IOException(Ui.Text("Файл уже существует. Выберите новое имя."));
            if (selected == TransferFormat.Sops)
            {
                await manager.WriteSopsTransfer(destination, ((SecretTitle)age.SelectedItem!).Id, ids,
                    ids != null && related.IsChecked == true, only?.Id);
                return Ui.Text("Зашифрованный файл экспорта сохранён.");
            }
            void Write(string? password) => manager.WriteTransfer(destination, selected, password, ids,
                ids != null && related.IsChecked == true, history.IsChecked == true, only?.Id);
            if (!protectedFile)
            {
                Write(null);
                return Ui.Text("Файл сохранён без шифрования.");
            }
            var repeat = MasterInput();
            try
            {
                bool saved = await ConfirmCredential(Ui.Text("Экспорт хранилища"), Ui.Text("Новый пароль экспорта (минимум 12 символов)"),
                    Ui.Text("Экспортировать"), MasterInput(), password =>
                    {
                        if (repeat.Text != password) throw new InvalidOperationException(Ui.Text("Пароли должны совпадать."));
                        Write(password);
                    }, description: !useZip ? null :
                        Ui.Text("Для совместимости с 7-Zip используйте латинские буквы, цифры и знаки ASCII."),
                    fields: [Labeled(Ui.Text("Повторите пароль"), repeat)], owner: dialog);
                return saved ? Ui.Text("Зашифрованный файл экспорта сохранён.") : null;
            }
            finally { repeat.Text = ""; }
        });
    }

    internal Func<Task<string?>>? ImportFilePicker { get; set; }

    private async Task<string?> PickImport(Window dialog)
    {
        if (ImportFilePicker != null) return await ImportFilePicker();
        var files = await dialog.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = Ui.Text("Импорт хранилища"), FileTypeFilter = [ArchiveType]
        });
        if (files.Count == 0) return null;
        return files[0].TryGetLocalPath() ?? throw new InvalidOperationException(Ui.Text("Выберите локальный файл."));
    }

    private Task ImportDialog()
    {
        var merge = new RadioButton { GroupName = "import", Content = Ui.Text("Дополнить хранилище"), IsChecked = true };
        var replace = new RadioButton { GroupName = "import", Content = Ui.Text("Заменить все секреты") };
        var replaceWarning = Label(Ui.Text("Замена удалит секреты и папки всех проектов. Проекты, пути, мастер-пароль и PIN сохранятся."), 14);
        var destinationMode = new ComboBox
        {
            ItemsSource = new[] { Ui.Text("Проекты из файла"), Ui.Text("Существующий проект"), Ui.Text("Новый проект") },
            SelectedIndex = 0, HorizontalAlignment = HorizontalAlignment.Stretch
        };
        var projects = manager.Projects;
        var current = manager.CurrentProject;
        var destinationProject = ProjectChoice(projects, current?.Name ?? "");
        if (current == null || current.Id == Guid.Empty) destinationProject.SelectedIndex = -1;
        destinationProject.PlaceholderText = Ui.Text("Выберите проект назначения.");
        var projectName = new TextBox();
        var existingRow = Labeled(Ui.Text("Проект назначения"), destinationProject);
        var newRow = new StackPanel { Spacing = 4, Children = {
            Labeled(Ui.Text("Название нового проекта"), projectName),
            Label(Ui.Text("Название проекта хранится без шифрования."), 13) } };
        var folders = new CheckBox { Content = Ui.Text("Сохранить иерархию папок"), IsChecked = true };
        var destinationHelp = Label("", 14);
        void UpdateDestination()
        {
            bool targeted = destinationMode.SelectedIndex != 0;
            existingRow.IsVisible = destinationMode.SelectedIndex == 1;
            newRow.IsVisible = destinationMode.SelectedIndex == 2;
            replace.IsEnabled = replace.IsVisible = replaceWarning.IsVisible = !targeted;
            if (targeted) merge.IsChecked = true;
            destinationHelp.Text = Ui.Text(targeted
                ? "Группы KeePass станут папками проекта. Записи из корня останутся в корне проекта. При переносе из Studio пути SOPS не импортируются."
                : "Верхние группы KeePass станут проектами, вложенные группы — папками. Записи из корня останутся без проекта. Названия проектов хранятся без шифрования.");
            if (folders.IsChecked != true)
                destinationHelp.Text = Ui.Text(targeted
                    ? "Все записи попадут в корень выбранного проекта. Пути SOPS не импортируются."
                    : "Верхние группы KeePass станут проектами. Вложенные папки не сохранятся.");
        }
        destinationMode.SelectionChanged += (_, _) => UpdateDestination();
        folders.IsCheckedChanged += (_, _) => UpdateDestination();
        UpdateDestination();
        var fields = new StackPanel { Spacing = 12, Children = {
            Label("Skopka Studio · JSON · YAML · CSV · Bitwarden JSON · KeePass · .env · SOPS · ZIP AES-256", 14),
            Labeled(Ui.Text("Куда импортировать"), destinationMode), existingRow, newRow, folders, destinationHelp,
            merge, Label(Ui.Text("При совпадении идентификаторов можно выбрать поля для обновления из KeePass. Одинаковые ключи age объединяются.")),
            replace, replaceWarning } };
        return TransferDialog(Ui.Text("Импорт хранилища"), Ui.Text("Выбрать файл…"), true, fields, async dialog =>
        {
            StudioProject? destination = destinationMode.SelectedIndex switch
            {
                1 => manager.ImportDestination(destinationProject.SelectedItem is StudioProject p
                    ? p.Id : throw new InvalidOperationException(Ui.Text("Выберите проект назначения.")), null),
                2 => manager.ImportDestination(null, projectName.Text),
                _ => null
            };
            var source = await PickImport(dialog);
            if (pendingSystemLock || source == null || !dialog.IsVisible) return null;
            bool keepFolders = folders.IsChecked == true;
            bool overwrite = destination == null && replace.IsChecked == true;
            VaultArchive? archive = null;
            TransferFormat format = default;
            using var cancel = new CancellationTokenSource(TimeSpan.FromMinutes(2));
            void Stop(object? sender, EventArgs e) => cancel.Cancel();
            dialog.Closed += Stop;
            try
            {
                var header = await Task.Run(() => SecretManager.TransferHeader(source), cancel.Token);
                if (pendingSystemLock || !dialog.IsVisible) return null;
                bool recovery = header == "studio" && new FileInfo(source).Length > ImportSafety.StudioLimit;
                if (recovery && !await ConfirmDiscard(dialog, Ui.Text("Большая резервная копия. Продолжить восстановление только из доверенного файла?"),
                    Ui.Text("Импорт хранилища"))) return null;
                async Task Read(string? password)
                {
                    var token = cancel.Token;
                    (format, archive) = await Task.Run(() => manager.ReadTransfer(source, password, token, recovery, destination, keepFolders), token);
                    token.ThrowIfCancellationRequested();
                }
                if (header == "sops")
                {
                    format = TransferFormat.Sops;
                    archive = await manager.ReadSopsTransfer(source, cancel.Token);
                }
                else if (header == "plain") await Read(null);
                else if (!await ConfirmCredentialAsync(Ui.Text("Импорт хранилища"),
                    Ui.Text(header == "kdbx" ? "Пароль базы KeePass" : "Пароль файла экспорта"),
                    Ui.Text("Просмотреть"), MasterInput(), Read, Path.GetFileName(source), owner: dialog)) return null;
                if (archive == null || pendingSystemLock || !dialog.IsVisible) return null;
                if (format == TransferFormat.Sops)
                    archive = SecretManager.RouteImport(archive, destination, keepFolders);
                var result = archive.ImportBlockReason(overwrite) == null
                    ? await manager.PlanImportAsync(archive, overwrite, cancel.Token) : null;
                cancel.Token.ThrowIfCancellationRequested();
                if (pendingSystemLock || !dialog.IsVisible || !manager.IsOpen) return null;
                dialog.Closed -= Stop;
                cancel.CancelAfter(Timeout.Infinite);
                var choice = await ConfirmImport(dialog, format, archive, result, overwrite, destination);
                if (choice == null || result == null || pendingSystemLock || !manager.IsOpen) return null;
                manager.ApplyImport(result, choice.RestoreBindings, choice.Updates);
                string selectionWarning = "";
                if (destination != null)
                {
                    try { manager.SelectProject(destination.Id); }
                    catch (ProjectSelectionException) { selectionWarning = " " + Ui.Text("Импорт завершён, но выбрать проект не удалось."); }
                }
                ResetNavigation(keepPage: true);
                var updated = choice.Updates.Count;
                var message = result.KeePassUpdates.Count == 0
                    ? string.Format(Ui.Text("Добавлено записей: {0}. Пропущено совпадений: {1}."), result.Imported, result.Skipped)
                    : string.Format(Ui.Text("Добавлено записей: {0}. Обновлено: {1}. Пропущено совпадений: {2}."),
                        result.Imported, updated, result.Skipped - updated);
                return message + selectionWarning;
            }
            finally { dialog.Closed -= Stop; cancel.Cancel(); }
        });
    }

    private sealed record ImportChoice(bool RestoreBindings, Dictionary<Guid, KeePassFields> Updates);

    private async Task<ImportChoice?> ConfirmImport(Window owner, TransferFormat format, VaultArchive archive,
        SecretManager.ImportPlan? counts, bool replace, StudioProject? destination)
    {
        var dialog = PinWindow(Ui.Text("Предпросмотр импорта"));
        dialog.Width = counts is { KeePassUpdates.Count: > 0 } ? Math.Clamp(Width - 80, 720, 940) : 510;
        var panel = new StackPanel { Margin = new Thickness(24), Spacing = 14 };
        panel.Children.Add(Label(format.Name(), 19));
        panel.Children.Add(Label(string.Format(Ui.Text("Записей в файле: {0}. Проектов: {1}. Версий: {2}."),
            archive.Secrets.Length + archive.KeePassSkipped, archive.Projects.Length, archive.Secrets.Sum(e => e.History.Length))));
        var selected = new Dictionary<Guid, KeePassFields>();
        var summary = Label("");
        var apply = DialogButton(Ui.Text(replace ? "Заменить все секреты" : "Импортировать"), replace ? "danger" : "accent");
        if (counts is { KeePassUpdates.Count: > 0 })
            panel.Children.Add(FieldChangeList(dialog, counts, selected, summary, apply));
        var skipped = archive.KeePassOmissions.Concat(counts?.KeePassDuplicates ?? []).ToArray();
        if (skipped.Length > 0)
        {
            var heading = Label(string.Format(Ui.Text("Пропущенные записи ({0})"), skipped.Length));
            heading.FontWeight = Avalonia.Media.FontWeight.SemiBold;
            var list = new ListBox
            {
                MaxHeight = 210, ItemsSource = skipped,
                ItemTemplate = new FuncDataTemplate<KeePassSkip>((entry, _) => KeePassSkipRow(entry))
            };
            AutomationProperties.SetName(list, heading.Text);
            panel.Children.Add(new StackPanel { Spacing = 6, Children = { heading, list } });
        }
        if (counts == null)
        {
            panel.Children.Add(ErrorLabel(archive.ImportBlockReason(replace)!));
            var close = DialogButton(Ui.Text("Закрыть"));
            close.IsCancel = true;
            close.Click += (_, _) => dialog.Close(false);
            panel.Children.Add(close);
            await ShowPreview();
            return null;
        }
        if (archive.KeePassGeneratedTitles > 0)
            panel.Children.Add(Label(string.Format(Ui.Text("Автоматически названы записи без названия: {0}."), archive.KeePassGeneratedTitles), 14));
        if (counts.KeePassUpdates.Count == 0)
            summary.Text = string.Format(Ui.Text("Будет добавлено: {0}. Пропущено совпадений: {1}."), counts.Imported, counts.Skipped);
        panel.Children.Add(summary);
        panel.Children.Add(Label(destination == null ? Ui.Text("Назначение: проекты из файла") :
            string.Format(Ui.Text("Назначение: {0}"), destination.Name)));
        panel.Children.Add(Label(string.Format(Ui.Text("Будет добавлено папок: {0}."),
            counts.Default.Folders.Length - (replace ? 0 : manager.Folders.Length))));
        var bindings = new CheckBox { Content = Ui.Text("Восстановить привязки и связи совпавших записей") };
        if (counts.Changes.Length > 0)
        {
            panel.Children.Add(bindings);
            panel.Children.Add(new ScrollViewer { MaxHeight = 140, Content = Label(string.Join("\n", counts.Changes), 13) });
        }
        if (format == TransferFormat.KeePass)
            panel.Children.Add(Label(Ui.Text("Корзина, история, вложения и сторонние дополнительные поля KeePass не переносятся."), 14));
        if (format == TransferFormat.Env)
            panel.Children.Add(Label(Ui.Text(destination == null ? "Каждая переменная станет токеном без проекта. Повторный импорт создаст новые записи." : "Каждая переменная станет токеном. Повторный импорт создаст новые записи."), 14));
        if (format == TransferFormat.Bitwarden)
            panel.Children.Add(Label(Ui.Text("Импортируются логины с первым URL, заметки, SSH и поля Studio. Вложения, TOTP и другие дополнительные поля не переносятся."), 14));
        if (replace)
        {
            var confirm = new CheckBox { Content = Label(Ui.Text("Подтверждаю удаление всех текущих секретов, ключей и папок")) };
            panel.Children.Add(confirm);
            apply.IsEnabled = false;
            confirm.IsCheckedChanged += (_, _) => apply.IsEnabled = confirm.IsChecked == true;
        }
        var cancel = DialogButton(Ui.Text("Отмена"));
        cancel.IsCancel = true;
        cancel.Click += (_, _) => dialog.Close(false);
        apply.Click += (_, _) => dialog.Close(true);
        panel.Children.Add(Pair(apply, cancel));
        return await ShowPreview() ? new ImportChoice(bindings.IsChecked == true, selected) : null;

        async Task<bool> ShowPreview()
        {
            dialog.Content = new ScrollViewer { MaxHeight = Math.Clamp(Height - 100, 260, 650), Content = panel };
            var previous = pinDialog;
            pinDialog = dialog;
            try { return await dialog.ShowDialog<bool>(owner); }
            finally { pinDialog = previous; }
        }
    }

    private static string KeePassName(string name) => string.IsNullOrWhiteSpace(name)
        ? Ui.Text("Без названия") : name.Trim().ReplaceLineEndings(" ");

    private static string KeePassPath(string[] groups) => groups.Length == 0
        ? Ui.Text("Корень базы") : string.Join(" › ", groups.Select(KeePassName));

    private Control FieldChangeList(Window dialog, SecretManager.ImportPlan plan, Dictionary<Guid, KeePassFields> selected,
        TextBlock summary, Button apply)
    {
        int added = plan.Imported, matches = plan.Skipped;
        var updates = plan.KeePassUpdates;
        var changes = updates.Values.Select(update => update.Change).ToArray();
        dialog.Closed += (_, _) => updates = null;
        var currentLabel = Ui.Text("Сейчас в Studio");
        var incomingLabel = Ui.Text("Из KeePass");

        static Grid ComparisonRow(Control caption, Control current, Control incoming) =>
            Pair(caption, Pair(current, incoming), "174,*");

        string Read(Guid id, KeePassFields field, bool incoming)
        {
            if (updates == null || !manager.IsOpen || pendingSystemLock) return "";
            var pair = updates[id];
            var entry = incoming ? pair.Source : pair.Current;
            return field switch
            {
                KeePassFields.Login => entry.Details.Login,
                KeePassFields.Url => entry.Details.Service,
                KeePassFields.Note => entry.Details.Note,
                KeePassFields.Password or KeePassFields.NoteContent => entry.Value,
                _ => throw new ArgumentOutOfRangeException(nameof(field))
            };
        }

        var invalid = new HashSet<Guid>();
        void Refresh()
        {
            apply.IsEnabled = invalid.Count == 0;
            summary.Text = string.Format(Ui.Text("Добавить записей: {0}. Обновить: {1}. Пропустить совпадений: {2}."),
                added, selected.Count, matches - selected.Count);
        }

        Control Options(KeePassChange change)
        {
            var name = KeePassName(change.LocalName);
            if (change.Project.Length > 0) name = KeePassName(change.Project) + " / " + name;
            var title = Label(name, 14);
            title.FontWeight = Avalonia.Media.FontWeight.SemiBold;
            var source = Label("KeePass · " + KeePassPath(change.Groups) + " › " + KeePassName(change.SourceName)
                + "  ·  #" + change.Id.ToString("N")[..8], 13);
            source.Opacity = 0.8;
            var fields = new StackPanel { Spacing = 6, Margin = new Thickness(0, 6, 0, 0) };
            fields.Children.Add(ComparisonRow(Label(Ui.Text("Поле"), 13), Label(currentLabel, 13), Label(incomingLabel, 13)));
            var error = ErrorLabel(Ui.Text("Оставьте хотя бы одно поле — логин, пароль или URL."), 13);
            error.IsVisible = invalid.Contains(change.Id);
            void Field(KeePassFields field, string label)
            {
                if (!change.Fields.HasFlag(field)) return;
                bool protect = field is KeePassFields.Password or KeePassFields.NoteContent;
                TextBox Cell(bool incoming)
                {
                    var column = incoming ? incomingLabel : currentLabel;
                    return ComparisonValue(dialog, name + " · " + label + " · " + column, protect,
                        () => Read(change.Id, field, incoming));
                }
                var caption = change.Clears.HasFlag(field) ? string.Format(Ui.Text("{0} (очистить)"), label) : label;
                var option = new CheckBox
                {
                    Content = caption, VerticalAlignment = VerticalAlignment.Center,
                    IsChecked = selected.GetValueOrDefault(change.Id).HasFlag(field)
                };
                AutomationProperties.SetName(option, name + " · " + caption);
                option.IsCheckedChanged += (_, _) =>
                {
                    var value = selected.GetValueOrDefault(change.Id);
                    value = option.IsChecked == true ? value | field : value & ~field;
                    if (value == KeePassFields.None) selected.Remove(change.Id);
                    else selected[change.Id] = value;
                    error.IsVisible = !change.KeepsContent(value);
                    if (error.IsVisible) invalid.Add(change.Id);
                    else invalid.Remove(change.Id);
                    Refresh();
                };
                fields.Children.Add(ComparisonRow(option, Cell(false), Cell(true)));
            }
            Field(KeePassFields.Login, Ui.Text("Логин"));
            Field(KeePassFields.Password, Ui.Text("Пароль"));
            Field(KeePassFields.Url, "URL");
            Field(KeePassFields.NoteContent, Ui.Text("Текст заметки"));
            Field(KeePassFields.Note, Ui.Text("Заметка"));
            return new StackPanel { Spacing = 2, Margin = new Thickness(0, 3), Children = { title, source, fields, error } };
        }

        Refresh();
        var heading = Label(string.Format(Ui.Text("Записи с отличиями ({0})"), changes.Length));
        heading.FontWeight = Avalonia.Media.FontWeight.SemiBold;
        var list = new ListBox
        {
            MaxHeight = 340, ItemsSource = changes,
            ItemTemplate = new FuncDataTemplate<KeePassChange>((change, _) => Options(change))
        };
        AutomationProperties.SetName(list, heading.Text);
        return new StackPanel { Spacing = 6, Children = {
            heading, Label(Ui.Text("Выберите поля для обновления из KeePass. Предыдущая версия каждой записи сохранится в истории."), 14), list
        } };
    }

    private TextBox ComparisonValue(Window dialog, string name, bool protect, Func<string> read)
    {
        var box = new TextBox
        {
            IsReadOnly = true, IsUndoEnabled = false, TextWrapping = Avalonia.Media.TextWrapping.Wrap,
            MaxHeight = 108, VerticalContentAlignment = VerticalAlignment.Center,
            Watermark = Ui.Text("Не заполнено")
        };
        AutomationProperties.SetName(box, name);
        if (!protect)
        {
            box.Text = read();
            return box;
        }
        // Never put a hidden secret in Text, the undo buffer, a tooltip or an automation label.
        if (read().Length == 0) return box;
        box.Text = Mask;
        var show = SecretIcon(EyePath, Ui.Text("Показать") + " · " + name);
        show.Width = show.Height = 30;
        show.Margin = new Thickness(0, 0, 3, 0);
        box.InnerRightContent = show;
        bool revealed = false;
        void SetRevealed(bool visible)
        {
            if (visible == revealed) return;
            revealed = visible;
            box.Text = visible ? read() : Mask;
            show.Content = Glyph(visible ? HiddenPath : EyePath);
            var hint = Ui.Text(visible ? "Скрыть" : "Показать") + " · " + name;
            ToolTip.SetTip(show, hint);
            AutomationProperties.SetName(show, hint);
            if (visible)
            {
                dialog.Deactivated += HideValue;
                dialog.Closed += HideValue;
            }
            else
            {
                dialog.Deactivated -= HideValue;
                dialog.Closed -= HideValue;
            }
        }
        void HideValue(object? sender, EventArgs args) => SetRevealed(false);
        show.Click += (_, _) => SetRevealed(!revealed && dialog.IsVisible && manager.IsOpen && !pendingSystemLock);
        box.DetachedFromVisualTree += (_, _) => SetRevealed(false);
        return box;
    }

    private static Control KeePassSkipRow(KeePassSkip entry)
    {
        var path = KeePassPath(entry.Groups);
        var title = Label(KeePassName(entry.Name), 14);
        title.FontWeight = Avalonia.Media.FontWeight.SemiBold;
        var location = Label(path + "  ·  #" + entry.Id.ToString("N")[..8], 13);
        location.Opacity = 0.8;
        var reason = Ui.Text(entry.Reason switch
        {
            KeePassSkipReason.Empty => "Логин, URL, пароль и заметка не заполнены.",
            KeePassSkipReason.ExistingId => "В хранилище уже есть запись с таким идентификатором.",
            KeePassSkipReason.ExistingAgeKey => "Такой ключ age уже есть в хранилище.",
            KeePassSkipReason.RepeatedAgeKey => "Такой ключ age уже встречался в этом файле.",
            _ => throw new ArgumentOutOfRangeException(nameof(entry))
        });
        return new StackPanel
        {
            Spacing = 2, Margin = new Thickness(0, 3),
            Children = { title, location, entry.Reason == KeePassSkipReason.Empty ? ErrorLabel(reason, 13) : Label(reason, 13) }
        };
    }
}
