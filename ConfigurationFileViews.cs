using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;

namespace Skopka.Studio;

internal sealed partial class StudioWindow
{
    private const string SearchGlyph = "M10 2A8 8 0 1 0 14.9 16.3L20.6 22L22 20.6L16.3 14.9A8 8 0 0 0 10 2Z M10 4A6 6 0 1 1 10 16A6 6 0 1 1 10 4Z";

    private static void SearchAction(TextBox box, bool focusShortcut = false)
    {
        const string cross = "M4 5.5L5.5 4L12 10.5L18.5 4L20 5.5L13.5 12L20 18.5L18.5 20L12 13.5L5.5 20L4 18.5L10.5 12Z";
        var button = SecretIcon(SearchGlyph, Ui.Text("Поиск"));
        button.Width = button.Height = 28;
        box.InnerRightContent = button;
        bool? filled = null;
        void Update()
        {
            var hasText = !string.IsNullOrEmpty(box.Text);
            if (filled == hasText) return;
            filled = hasText;
            button.Content = Glyph(hasText ? cross : SearchGlyph);
            var hint = Ui.Text(hasText ? "Очистить поиск" : "Поиск");
            ToolTip.SetTip(button, !hasText && focusShortcut ? ShortcutTip(hint, Key.F) : hint);
            AutomationProperties.SetName(button, hint);
        }
        button.Click += (_, _) => { box.Text = ""; box.Focus(); };
        box.TextChanging += (_, _) => Update();
        Update();
    }

    private enum FileSource { Recent, Disk, Project, Settings }
    private sealed record FileSelection(FileSource Source, string? Path = null, string? Query = null);

    private async Task<FileSelection?> ConfigurationFileDialog(bool projectSearch, string? queryText = null)
    {
        var dialog = PinWindow(Ui.Text(projectSearch ? "Файл проекта" : "Открыть"));
        dialog.Width = 620;
        var list = new StackPanel { Spacing = 4 };
        var search = new TextBox { Text = queryText, Watermark = Ui.Text("Поиск по имени или пути"), IsVisible = projectSearch };
        SearchAction(search);
        AutomationProperties.SetName(search, Ui.Text("Поиск файлов проекта"));
        var browse = new Button { Content = Ui.Text("Открыть файл…") };
        var project = new Button { Content = Ui.Text("Файл проекта…") };
        browse.Classes.Add("accent");
        browse.Click += (_, _) => dialog.Close(new FileSelection(FileSource.Disk));
        project.Click += (_, _) => dialog.Close(new FileSelection(FileSource.Project));
        var buttons = Row(browse, project);
        project.IsVisible = !projectSearch;
        var space = manager.CurrentProject;
        var scope = Row(ColorDot(space?.Color ?? "#43B79B"), Label(space?.Name ?? Ui.Text("Все проекты"), 15));
        var rows = projectSearch ? manager.ProjectFiles.Select(p => (p.File, Owner: (PublicProject?)p.Project)).ToArray()
            : manager.RecentFiles.Select(file => (File: file, Owner: manager.FileOwner(file))).ToArray();
        string? firstMatch = null;
        void Filter()
        {
            firstMatch = null;
            list.Children.Clear();
            var query = search.Text?.Trim() ?? "";
            foreach (var (file, owner) in rows)
            {
                var title = manager.FileLabel(file);
                if (!file.Contains(query, StringComparison.OrdinalIgnoreCase) &&
                    !title.Contains(query, StringComparison.OrdinalIgnoreCase) &&
                    owner?.Name.Contains(query, StringComparison.OrdinalIgnoreCase) != true) continue;
                firstMatch ??= file;
                var name = Label(title, 15);
                name.FontWeight = FontWeight.SemiBold;
                name.MaxWidth = 490;
                name.TextWrapping = TextWrapping.NoWrap;
                name.TextTrimming = TextTrimming.CharacterEllipsis;
                var caption = Row(ColorDot(owner?.Color ?? "#94A3B8"), name);
                var location = Label((owner == null ? "" : owner.Name + " · ") + file, 13);
                location.Classes.Add("secondary");
                location.TextWrapping = TextWrapping.NoWrap;
                location.TextTrimming = TextTrimming.CharacterEllipsis;
                var button = new Button
                {
                    HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch,
                    Padding = new Thickness(12, 8), Content = new StackPanel { Spacing = 3, Children = { caption, location } }
                };
                button.Classes.Add("footerTool");
                ToolTip.SetTip(button, file);
                AutomationProperties.SetName(button, file);
                button.Click += (_, _) => dialog.Close(new FileSelection(FileSource.Recent, file));
                if (!projectSearch) list.Children.Add(button);
                else
                {
                    var edit = SecretIcon(EditPath, Ui.Text("Настройки файла") + " · " + title);
                    edit.Click += (_, _) => dialog.Close(new FileSelection(FileSource.Settings, file, query));
                    list.Children.Add(Pair(button, edit, "*,Auto"));
                }
            }
            if (list.Children.Count == 0)
                list.Children.Add(Label(Ui.Text(!projectSearch ? "Нет недавно открытых файлов." :
                    query.Length > 0 ? "Совпадений нет" : "Нет прикреплённых файлов."), 14));
        }
        Filter();
        search.TextChanged += (_, _) => Filter();
        search.KeyDown += (_, e) =>
        {
            if (e.Key != Key.Enter || firstMatch == null) return;
            e.Handled = true;
            dialog.Close(new FileSelection(FileSource.Recent, firstMatch));
        };
        var heading = Label(Ui.Text("Недавно открытые"), 19);
        heading.IsVisible = !projectSearch;
        dialog.Content = new StackPanel { Margin = new Thickness(24), Spacing = 12, Children =
        {
            scope, heading, search,
            new ScrollViewer { Content = list, MaxHeight = Math.Clamp(Bounds.Height - 260, 200, 480) }, buttons
        }};
        dialog.KeyDown += (_, e) => { if (e.Key == Key.Escape) dialog.Close(); };
        dialog.Opened += (_, _) => Dispatcher.UIThread.Post(() =>
        {
            if (projectSearch) search.Focus();
            else browse.Focus();
        }, DispatcherPriority.Input);
        pinDialog = dialog;
        try { return await dialog.ShowDialog<FileSelection?>(this); }
        finally { pinDialog = null; SetStatus(""); }
    }

    private async Task<bool> FileSettings(string file, string? detected, Guid selectedKey, bool? sops)
    {
        var current = manager.Attachment(file);
        var name = new TextBox { Text = current?.DisplayName ?? "", Watermark = Path.GetFileName(file), MaxLength = 100 };
        var nameField = Labeled(Ui.Text("Название в проекте"), name);
        var options = manager.Projects.Prepend(StudioProject.UnassignedOption).ToArray();
        var preferred = current?.Project ?? manager.CurrentProject?.Id;
        var project = ProjectChoice(options, options.FirstOrDefault(p => p.Id == preferred)?.Name ?? "");
        var formats = new ComboBox { HorizontalAlignment = HorizontalAlignment.Stretch,
            ItemsSource = Configuration.Formats.Prepend(Ui.Text("Авто")).ToArray(),
            SelectedIndex = Array.IndexOf(Configuration.Formats, current?.Syntax ?? detected) + 1 };
        var keys = new ComboBox { HorizontalAlignment = HorizontalAlignment.Stretch };
        var explanation = Label("", 13);
        explanation.Classes.Add("secondary");
        var keyField = Labeled(Ui.Text("Ключ age"), keys);
        var formatField = Labeled(Ui.Text("Формат файла"), formats);
        var available = Array.Empty<SecretTitle>();
        void Update()
        {
            var id = ((StudioProject)project.SelectedItem!).Id;
            var attached = id != Guid.Empty;
            var inScope = manager.CurrentProject is not { } scope || scope.Id == id;
            nameField.IsVisible = formatField.IsVisible = attached;
            keyField.IsVisible = attached && manager.IsOpen && inScope;
            available = keyField.IsVisible ? manager.ConfigurationKeys(id) : [];
            keys.ItemsSource = available.Select(k => k.ToString()).Prepend(Ui.Text("Без ключа")).ToArray();
            keys.SelectedIndex = Array.FindIndex(available, k => k.Id == selectedKey) + 1;
            explanation.Text = Ui.Text(!attached ? "Без проекта формат и ключ не сохраняются." :
                !inScope ? "Чтобы выбрать ключ, переключитесь на проект файла." :
                !manager.IsOpen ? "Для выбора ключа разблокируйте секреты." :
                "Для файла доступны только ключи этого проекта.");
        }
        project.SelectionChanged += (_, _) => Update();
        Update();
        var fields = new StackPanel { Spacing = 12, Children = { Label(file, 14),
            Labeled(Ui.Text("Проект"), project), nameField, formatField, keyField, explanation } };
        if (current != null)
        {
            var fileId = current.Id.ToString();
            var idBox = new TextBox { Text = fileId, IsReadOnly = true };
            var copy = SecretIcon(CopyPath, Ui.Text("Копировать ID файла"));
            InputTools(idBox, copy);
            var idField = Labeled(Ui.Text("ID файла для API"), idBox);
            var notice = Label("", 13);
            notice.IsVisible = false;
            copy.Click += async (_, _) =>
            {
                if (pendingSystemLock || !idField.IsVisible) return;
                try
                {
                    await CopyText(fileId);
                    SetMessage(notice, Ui.Text("Значение скопировано."));
                }
                catch (Exception) { SetMessage(notice, Ui.Text("Системный буфер обмена недоступен."), error: true); }
                notice.IsVisible = idField.IsVisible;
            };
            // Moving to a different project creates a new attachment on save.
            project.SelectionChanged += (_, _) =>
            {
                idField.IsVisible = (project.SelectedItem as StudioProject)?.Id == current.Project;
                notice.IsVisible = false;
            };
            fields.Children.Add(idField);
            fields.Children.Add(notice);

            var remove = new Button { Content = Ui.Text("Удалить из проекта") };
            remove.Classes.Add("danger");
            var error = ErrorLabel("");
            error.IsVisible = false;
            remove.Click += async (_, _) =>
            {
                if (TopLevel.GetTopLevel(remove) is not Window dialog || pendingSystemLock) return;
                var message = manager.FileLabel(file) + "\n" + file + "\n\n" +
                    Ui.Text("Удалить привязку и настройки файла? Сам файл останется на диске.");
                if (!await ConfirmDiscard(dialog, message, Ui.Text("Удалить из проекта"), "Удалить из проекта", "Отмена")) return;
                try
                {
                    manager.ConfigureFile(file, Guid.Empty, null, Guid.Empty);
                    dialog.Close(true);
                }
                catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException or
                    InvalidDataException or System.Security.Cryptography.CryptographicException)
                {
                    error.Text = Ui.Text("Не удалось сохранить настройки файла.");
                    error.IsVisible = true;
                }
            };
            fields.Children.Add(remove);
            fields.Children.Add(error);
        }
        return await ProjectDialog(Ui.Text("Настройки файла"), fields, project, () =>
        {
            var id = ((StudioProject)project.SelectedItem!).Id;
            if (current == null && id == Guid.Empty) throw new InvalidOperationException(Ui.Text("Выберите проект."));
            var key = keys.SelectedIndex > 0 ? available[keys.SelectedIndex - 1].Id : Guid.Empty;
            manager.ConfigureFile(file, id, formats.SelectedIndex > 0 ? Configuration.Formats[formats.SelectedIndex - 1] : null, key, key != Guid.Empty ? true : sops, name.Text ?? "");
        });
    }
}
