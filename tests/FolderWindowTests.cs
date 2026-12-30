using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media.Imaging;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Skopka.Studio;

internal static class FolderWindowTests
{
    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern nint SendMessageW(nint window, uint message, nint reason, nint data);

    internal static async Task Check(IClassicDesktopStyleApplicationLifetime desktop, StudioWindow window,
        SecretManager manager, string directory)
    {
        Window Active() => desktop.Windows.Last(w => w.IsVisible);
        T Field<T>(string name) where T : Control => Active().GetVisualDescendants().OfType<T>()
            .Single(c => AutomationProperties.GetName(c) == name);
        async Task Idle() => await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
        async Task Press(string text)
        {
            var button = Active().GetVisualDescendants().OfType<Button>().Single(b =>
                AutomationProperties.GetName(b) == text || Equals(b.Content, text));
            if (!button.IsEffectivelyEnabled || !button.IsEffectivelyVisible) throw new Exception("Unavailable: " + text);
            button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await Idle();
        }
        async Task WaitFor(Func<bool> ready)
        {
            for (int i = 0; i < 200; i++) { await Task.Delay(50); if (ready()) return; }
            throw new Exception("Dialog stalled: " + Active().Title);
        }
        async Task Preview(string name)
        {
            if (Environment.GetEnvironmentVariable("STUDIO_TEST_PREVIEW") != "1") return;
            await Task.Delay(220);
            var visual = (Control)Active().Content;
            using var bitmap = new RenderTargetBitmap(PixelSize.FromSize(visual.Bounds.Size, 1));
            bitmap.Render(visual);
            bitmap.Save(Path.Combine(AppContext.BaseDirectory, name + ".png"));
        }
        manager.Create("disposable test password");
        var source = FolderTests.KeePass(directory, includeBookmark: true);
        window.ImportFilePicker = () => Task.FromResult(source);
        window.Width = 1100;
        window.RequestedThemeVariant = ThemeVariant.Light;
        await Press("Base64");
        var encoded = Field<TextBox>("Base64");
        var decoded = Field<TextBox>("Декодированный текст");
        encoded.Text = "SGVsbG8=";
        await Idle();
        if (decoded.Text != "Hello" || !decoded.IsReadOnly || decoded.IsUndoEnabled || encoded.IsUndoEnabled)
            throw new Exception("Decoder output or undo history");
        encoded.Text = "invalid!";
        await Idle();
        if (!string.IsNullOrEmpty(decoded.Text) || !window.GetVisualDescendants().OfType<TextBlock>()
            .Any(t => t.Classes.Contains("error") && t.IsEffectivelyVisible && t.Text.StartsWith("Некорректная")))
            throw new Exception("Invalid Base64 left stale output or no warning");
        async Task Mode(string label)
        {
            var radio = window.GetVisualDescendants().OfType<RadioButton>().Single(b => Equals(b.Content, label));
            radio.IsChecked = true;
            await Idle();
        }
        encoded.Text = "SGVs bG8";
        await Press("Поменять местами");
        if (encoded.Text != "Hello" || decoded.Text != "SGVsbG8")
            throw new Exception("Swap added padding to unpadded input");
        await Mode("В Base64");
        if (decoded.Text != "SGVsbG8=") throw new Exception("Padding was not restored in standard mode");
        encoded.Text = "???>>>!";
        await Idle();
        if (decoded.Text != "Pz8/Pj4+IQ==") throw new Exception("Standard Base64 encoding");
        await Mode("В Base64URL");
        if (decoded.Text != "Pz8_Pj4-IQ" || encoded.Text != "???>>>!") throw new Exception("Base64URL encoding");
        await Preview("base64-url");
        await Press("Поменять местами");
        if (encoded.Text != "Pz8_Pj4-IQ" || decoded.Text != "???>>>!") throw new Exception("Reverse to decode");
        await Press("Поменять местами");
        if (encoded.Text != "???>>>!" || decoded.Text != "Pz8_Pj4-IQ") throw new Exception("Reverse to Base64URL");
        await Mode("Декодировать");
        encoded.Text = "SGVsbG8=";
        await Press("Очистить");
        if (!string.IsNullOrEmpty(encoded.Text) || !string.IsNullOrEmpty(decoded.Text))
            throw new Exception("Decoder clear failed");
        encoded.Text = "SGVsbG8=";
        await Press("Конфигурация");
        if (!string.IsNullOrEmpty(encoded.Text) || !string.IsNullOrEmpty(decoded.Text))
            throw new Exception("Decoder persisted after navigation");
        Console.WriteLine("PASS: Base64 and Base64URL modes, swap, live decoding, errors, clearing and navigation");
        await WaitFor(() => window.GetVisualDescendants().OfType<ConfigurationLines>().Any());
        var editor = Field<TextBox>("JSON");
        var lines = window.GetVisualDescendants().OfType<ConfigurationLines>().Single();
        var presenter = editor.GetVisualDescendants().OfType<SourcePresenter>().Single();
        var large = "{\r\n" + string.Join(",\r\n", Enumerable.Range(1, 3998)
            .Select(i => $"  \"key{i:D4}\": \"configuration value {i:D4}\"")) + "\r\n}";
        editor.Text = large;
        editor.Focus();
        await WaitFor(() => Field<TreeView>("Дерево ключей").ItemCount == 1);
        await Idle();
        var original = presenter.TextLayout;
        var lastPosition = editor.Text.LastIndexOf("value", StringComparison.Ordinal);
        editor.SelectionStart = 3;
        var timer = System.Diagnostics.Stopwatch.StartNew();
        int rebuilds = 0;
        for (int step = 0; step < 12; step++)
        {
            editor.SelectionEnd = lastPosition + step % 5;
            if (presenter.TextLayout != original) rebuilds++;
        }
        Console.WriteLine($"Selection 4000 lines: {timer.ElapsedMilliseconds} ms for 12 changes, {rebuilds} layout misses");
        if (rebuilds != 0 || editor.SelectedText != editor.Text[3..(lastPosition + 1)])
            throw new Exception("Selecting text rebuilt the document or changed the selection");
        editor.SelectionStart = lastPosition;
        editor.SelectionEnd = 3;
        if (editor.SelectedText != editor.Text[3..lastPosition]) throw new Exception("Reverse selection lost text");
        editor.SelectAll();
        await Idle();
        if (presenter.TextLayout != original || editor.SelectedText != large)
            throw new Exception("Select all changed layout or source");
        var paint = new Avalonia.Media.DrawingGroup();
        using (var context = paint.Open()) lines.RangeLayer.Render(context);
        var painted = paint.GetBounds();
        if (painted.Height <= 0 || painted.Height > lines.RangeLayer.Bounds.Height + original.TextLines[0].Height * 2)
            throw new Exception($"Selection should only paint visible lines: {painted}");
        editor.ClearSelection();
        editor.CaretIndex = 0;
        await Idle();
        int SourcePoint(int line)
        {
            var pt = presenter.TranslatePoint(new Point(18, line * presenter.TextLayout.TextLines[0].Height + 4), window)!.Value * window.RenderScaling;
            return (int)pt.X | ((int)pt.Y << 16);
        }
        var editorHandle = window.TryGetPlatformHandle()!.Handle;
        var startSelection = SourcePoint(1);
        SendMessageW(editorHandle, 0x0200, 0, startSelection);
        SendMessageW(editorHandle, 0x0201, 1, startSelection);
        var dragTimer = System.Diagnostics.Stopwatch.StartNew();
        for (int step = 2; step <= 13; step++)
        {
            SendMessageW(editorHandle, 0x0200, 1, SourcePoint(step));
            await Task.Delay(16);
        }
        SendMessageW(editorHandle, 0x0202, 0, SourcePoint(13));
        await Idle();
        Console.WriteLine($"Selection by mouse: {dragTimer.ElapsedMilliseconds} ms for 12 steps including event delays");
        if (presenter.TextLayout != original || !editor.SelectedText.Contains("key0012") || editor.SelectedText.Contains("key0014"))
            throw new Exception($"Mouse drag: changed layout {presenter.TextLayout != original}, range {editor.SelectionStart}-{editor.SelectionEnd}");
        await Preview("source-selection");
        Console.WriteLine("PASS: 4000-line source selection, viewport, reverse selection and mouse drag without relayout");
        editor.ClearSelection();
        editor.CaretIndex = 0;

        foreach (var sample in new[] {
            "{\r\n  \"db\": {\r\n    \"port\": 42\r\n  },\r\n  \"next\": 1\r\n}",
            "root:\n  db:\n    port: 42\n  next: 1" })
        {
            editor.Text = sample;
            await Task.Delay(420);
            var count = presenter.TextLayout.TextLines.Count;
            lines.ToggleFold(1);
            await Task.Delay(90);
            var next = sample.IndexOf("next", StringComparison.Ordinal);
            var layout = presenter.TextLayout;
            if (layout.TextLines.Count >= count || editor.Text != sample ||
                !layout.TextLines.Any(l => l.FirstTextSourceIndex == sample.LastIndexOf('\n', next) + 1))
                throw new Exception($"Fold lost original line {next} ({count}): " +
                    string.Join(", ", layout.TextLines.Select(l => $"{l.FirstTextSourceIndex}/{l.Length}")));
            editor.SelectAll();
            await Idle();
            if (editor.SelectedText != sample || presenter.TextLayout != layout)
                throw new Exception("Selection changed folded text or lost hidden content");
            editor.ClearSelection();
            editor.CaretIndex = next;
            await Idle();
            if (lines.CurrentLine != sample[..next].Count(c => c == '\n') + 1) throw new Exception("Folded line number");
            await Preview(sample.StartsWith('{') ? "fold-json" : "fold-yaml");
            editor.Text = sample.Replace(": 1", ": 10");
            await Task.Delay(320);
            if (presenter.TextLayout.TextLines.Count >= count) throw new Exception("Edit unfolded a sibling");
            Field<TextBox>("Поиск").Text = "port";
            await Task.Delay(170);
            if (editor.SelectedText != "port" || presenter.TextLayout.TextLines.Count != count)
                throw new Exception("Search failed to reveal folded match");
            Field<TextBox>("Поиск").Clear();
            await Idle();
        }
        editor.TextWrapping = Avalonia.Media.TextWrapping.Wrap;
        ScrollViewer.SetHorizontalScrollBarVisibility(editor, Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled);
        string longValue = new string('x', 480) + "needle" + new string('y', 550);
        foreach (var sample in new[] {
            "{\n  \"secret\": \"" + longValue + "\",\n  \"next\": 1\n}",
            "root:\n  secret: " + longValue + "\n  next: 1",
            "A=1\nSECRET=" + longValue + "\nNEXT=1",
            "[main]\nsecret=" + longValue + "\nnext=1" })
        {
            editor.Text = sample;
            await Task.Delay(400);
            int before = presenter.TextLayout.TextLines.Count;
            lines.ToggleFold(1);
            await Task.Delay(120);
            if (editor.Text != sample || presenter.TextLayout.TextLines.Count >= before)
                throw new Exception("Wrapped value did not fold: " + sample[0]);
            await Preview("wrapped-" + (int)sample[0]);
            Field<TextBox>("Поиск").Text = "needle";
            await Task.Delay(180);
            if (editor.SelectedText != "needle" || presenter.TextLayout.TextLines.Count != before)
                throw new Exception("Search failed to reveal wrapped value");
            Field<TextBox>("Поиск").Clear();
            await Idle();
        }
        Console.WriteLine("PASS: wrapped scalar folding, search and source preservation in JSON, YAML, dotenv and INI");
        editor.Text = "{\"notes\": \"original\"}";
        await Task.Delay(400);
        Field<CheckBox>("Поиск по пути").IsChecked = true;
        Field<TextBox>("Поиск").Text = "notes";
        await Idle();
        if (!Field<Button>("Копировать путь к полю · $.notes").IsEffectivelyVisible)
            throw new Exception("Missing full field path at the selected leaf");
        await Press("Изменить значение");
        var value = Field<TextBox>("Значение JSON");
        string draft = string.Join("\n", Enumerable.Repeat("Long text for editing in the field.", 40));
        value.Text = draft;
        await WaitFor(() => value.IsFocused && value.Bounds.Height > 200);
        value.CaretIndex = 47;
        var beforeExpand = value.Bounds;
        await Press("Развернуть поле");
        await WaitFor(() => value.Bounds.Height > beforeExpand.Height && value.Bounds.Width > beforeExpand.Width);
        if (!value.IsFocused || value.CaretIndex != 47 || value.Text != draft || !editor.Text.Contains("original"))
            throw new Exception("Expansion changed the draft or focus");
        await Preview("expanded-field");
        await Press("Свернуть поле");
        await WaitFor(() => value.Bounds.Size == beforeExpand.Size);
        if (!value.IsFocused || value.CaretIndex != 47 || value.Text != draft || value.IsReadOnly)
            throw new Exception("Collapse changed the draft or focus");
        await Press("Развернуть поле");
        value.RaiseEvent(new Avalonia.Input.KeyEventArgs { RoutedEvent = Avalonia.Input.InputElement.KeyDownEvent, Key = Avalonia.Input.Key.Escape });
        await WaitFor(() => value.IsReadOnly && value.Bounds.Height < 100);
        if (value.Text != "original" || Field<Button>("Развернуть поле").IsEffectivelyVisible)
            throw new Exception("Escape retained expanded draft");
        Field<TextBox>("Поиск").Clear();
        Field<CheckBox>("Поиск по пути").IsChecked = false;
        Console.WriteLine("PASS: expanding multiline field preserves focus, caret and draft, Escape resets layout");
        editor.Clear();
        await Idle();
        Console.WriteLine("PASS: native JSON/YAML folding, original offsets, gutter and search");
        await Press("Основное меню");
        await Press("Мои секреты");
        Field<TextBox>("Поиск записей").Text = "Bookmark";
        await Idle();
        await Press("Импорт");
        var mode = Field<ComboBox>("Куда импортировать");
        if (mode.SelectedIndex != 0) throw new Exception("Changed default destination");
        mode.SelectedIndex = 2;
        Field<TextBox>("Название нового проекта").Text = "Infrastructure";
        await Idle();
        if (Active().GetVisualDescendants().OfType<RadioButton>().Single(b => Equals(b.Content, "Заменить все секреты")).IsEnabled)
            throw new Exception("Targeted import permitted global replacement");
        await Preview("folder-import");
        await Press("Выбрать файл…");
        await WaitFor(() => Active().GetVisualDescendants().OfType<TextBox>()
            .Any(c => AutomationProperties.GetName(c) == "Пароль базы KeePass"));
        Field<TextBox>("Пароль базы KeePass").Text = "incorrect";
        await Press("Просмотреть");
        await WaitFor(() => Active().GetVisualDescendants().OfType<TextBlock>()
            .Any(t => t.Text?.StartsWith("Не удалось открыть базу KeePass.") == true));
        Field<TextBox>("Пароль базы KeePass").Text = FolderTests.Password;
        await Press("Просмотреть");
        await WaitFor(() => Active().Title == "Предпросмотр импорта");
        await Preview("folder-preview");
        var skipped = Field<ListBox>("Пропущенные записи (1)");
        await WaitFor(() => skipped.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text == "Empty"));
        var labels = skipped.GetVisualDescendants().OfType<TextBlock>().Where(t => t.IsEffectivelyVisible).Select(t => t.Text).ToArray();
        if (!labels.Contains("Логин, URL, пароль и заметка не заполнены.") ||
            !labels.Any(t => t?.StartsWith("Work  ·  #") == true))
            throw new Exception("Missing KeePass skip reason or location");
        if (manager.Projects.Length != 0 || !Active().GetVisualDescendants().OfType<TextBlock>()
            .Any(t => t.Text == "Будет добавлено папок: 4.")) throw new Exception("Preview mismatch");
        await Press("Импортировать");
        await WaitFor(() => Active() == window && manager.CurrentProject?.Name == "Infrastructure");
        if (Field<TextBox>("Поиск записей").Text != "Bookmark" || Field<ListBox>("Записи").ItemCount != 1)
            throw new Exception("Import reset the search");
        Field<TextBox>("Поиск записей").Text = "";
        await Idle();
        var picker = Field<Button>("Выбор проекта");
        var projects = (MenuFlyout)picker.Flyout;
        projects.ShowAt(picker);
        await Task.Delay(170);
        var query = (TextBox)((MenuItem)projects.Items[0]).Header;
        query.Text = "STRUCT";
        await Idle();
        if (!query.IsFocused || !projects.IsOpen ||
            projects.Items.OfType<MenuItem>().Single(m => AutomationProperties.GetName(m) == "Без проекта").IsVisible ||
            !projects.Items.OfType<MenuItem>().Single(m => AutomationProperties.GetName(m) == "Infrastructure").IsVisible)
            throw new Exception("Sidebar project search");
        projects.Hide();
        await Idle();
        var table = Field<ListBox>("Записи");
        if (table.ItemCount != 4) throw new Exception("Incorrect imported table");
        if (ToolTip.GetTip(Field<Button>("Копировать · Bookmark")) is not string bookmarkTip ||
            !bookmarkTip.Contains("Ctrl+U") || bookmarkTip.Contains("Ctrl+C") || bookmarkTip.Contains("Ctrl+Shift+C"))
            throw new Exception("URL-only entry should only advertise the URL shortcut");
        table.SelectedItem = table.Items.OfType<ListBoxItem>().Single(i => i.Tag is SecretTitle { Name: "Bookmark" });
        await Idle();
        if (Field<TextBox>("Сервис / URL").Text != "https://example.org" ||
            window.GetVisualDescendants().OfType<TextBox>().Any(c => c.IsEffectivelyVisible && AutomationProperties.GetName(c) == "Пароль"))
            throw new Exception("Bookmark should show the URL without a password mask");
        await Press("Закрыть карточку");
        await Preview("folder-table");
        await Press("Дерево");
        var tree = Field<TreeView>("Дерево секретов");
        var project = (TreeViewItem)tree.Items[0];
        var work = project.Items.OfType<TreeViewItem>().Single(i => i.Tag is SecretFolder);
        work.IsExpanded = true;
        await Idle();
        var child = work.Items.OfType<TreeViewItem>().Single(i => i.Tag is SecretFolder { Name: "Build / Deploy" });
        child.IsExpanded = true;
        tree.SelectedItem = child;
        await Idle();
        await Preview("folder-tree");
        await Press("Новая вложенная папка");
        Field<TextBox>("Название папки").Text = "Test folder";
        await Press("Сохранить");
        var added = manager.Folders.Single(f => f.Name == "Test folder");
        if (added.ParentId != ((SecretFolder)child.Tag).Id) throw new Exception("Folder parent");
        if (Field<TreeView>("Дерево секретов").SelectedItem is not TreeViewItem { Tag: SecretFolder { Name: "Test folder" } })
            throw new Exception("New folder was not revealed");
        var menu = (MenuFlyout)Field<Button>("Добавить запись").Flyout;
        menu.Items.OfType<MenuItem>().Single(m => Equals(m.Header, "Логин и пароль")).RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        await Idle();
        if (!Field<ComboBox>("Папка").SelectedItem.ToString().EndsWith("Test folder")) throw new Exception("New entry lost its folder");
        await Press("Закрыть карточку");
        window.Width = 1500;
        window.RequestedThemeVariant = ThemeVariant.Dark;
        await Task.Delay(150);
        Field<TextBox>("Поиск записей").Text = "Deploy";
        await Idle();
        tree = Field<TreeView>("Дерево секретов");
        var match = tree.GetVisualDescendants().OfType<TreeViewItem>().Single(i => i.Tag is SecretTitle { Name: "Deploy" });
        tree.SelectedItem = match;
        await Idle();
        if (Field<TextBox>("Название").Text != "Deploy") throw new Exception("Tree did not open entry");
        await Preview("folder-details");
        await Press("Изменить");
        var folder = Field<ComboBox>("Папка");
        if (!folder.SelectedItem.ToString().EndsWith("Build / Deploy")) throw new Exception("Missing original folder");
        folder.SelectedItem = folder.Items.Single(o => o.ToString().EndsWith("Test folder"));
        await Press("Сохранить запись");
        if (manager.Folders.Single(f => f.Id == added.Id).Entries.Length != 1) throw new Exception("Editor did not move entry");
        if (Field<TextBox>("Поиск записей").Text != "Deploy" ||
            Field<TreeView>("Дерево секретов").SelectedItem is not TreeViewItem { Tag: SecretTitle { Name: "Deploy" } })
            throw new Exception("Saving a folder change reset tree search or selection");

        var handle = window.TryGetPlatformHandle()!.Handle;
        int PointOn(TreeViewItem row)
        {
            var control = (Control)row.Header;
            var pt = control.TranslatePoint(new Point(8, control.Bounds.Height / 2), window)!.Value * window.RenderScaling;
            return (int)pt.X | ((int)pt.Y << 16);
        }
        TreeViewItem Deploy() => tree.GetVisualDescendants().OfType<TreeViewItem>()
            .Single(i => i.Tag is SecretTitle { Name: "Deploy" });
        var deployId = ((SecretTitle)Deploy().Tag).Id;
        async Task DragTo(TreeViewItem target, Guid? expected, bool cancel = false)
        {
            await Task.Delay(150);
            var start = PointOn(Deploy());
            var end = PointOn(target);
            SendMessageW(handle, 0x0200, 0, start);
            SendMessageW(handle, 0x0201, 1, start);
            SendMessageW(handle, 0x0200, 1, end);
            await Idle();
            if (!tree.IsEffectivelyVisible || !window.GetVisualDescendants().OfType<Canvas>().Any(c => c.IsEffectivelyVisible &&
                c.Children.FirstOrDefault() is Border { IsVisible: true, Width: > 100 } &&
                c.Children.Last() is Border { Child: TextBlock { Text: "Deploy" } }))
                throw new Exception("Missing secret drag feedback");
            if (cancel) window.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Escape });
            SendMessageW(handle, 0x0202, 0, end);
            await Idle();
            if (manager.CurrentProject?.Id != added.ProjectId ||
                new FolderIndex(manager.Folders).FolderFor(added.ProjectId, deployId) != expected)
                throw new Exception("Incorrect placement after dragging a secret");
        }
        await DragTo((TreeViewItem)tree.Items[0], added.Id, cancel: true);
        await DragTo((TreeViewItem)tree.Items[0], null);
        if (Field<TextBox>("Поиск записей").Text != "Deploy" || Field<TextBox>("Название").Text != "Deploy")
            throw new Exception("Moving to project root reset search or closed matching card");
        await Press("Закрыть карточку");
        Field<TextBox>("Поиск записей").Text = "";
        window.Width = 1030;
        await Task.Delay(180);
        TreeViewItem Folder(Guid id) => tree.GetVisualDescendants().OfType<TreeViewItem>()
            .Single(i => i.Tag is SecretFolder f && f.Id == id);
        Folder(((SecretFolder)work.Tag).Id).IsExpanded = true; await Idle();
        Folder(added.ParentId.Value).IsExpanded = true; await Idle();
        await DragTo(Folder(added.Id), added.Id);
        if (!tree.IsEffectivelyVisible || tree.SelectedItem != null) throw new Exception("Drag opened a narrow card");
        await Task.Delay(150);
        var click = PointOn(Deploy());
        SendMessageW(handle, 0x0200, 0, click);
        SendMessageW(handle, 0x0201, 1, click);
        SendMessageW(handle, 0x0202, 0, click);
        await Idle();
        if (tree.IsEffectivelyVisible || Field<TextBox>("Название").Text != "Deploy")
            throw new Exception("Normal click did not open a narrow card");
        window.Width = 1500; await Task.Delay(150);
        Console.WriteLine("PASS: drag to project root and nested folder, cancel, search and narrow clicks");
        await Press("Таблица");
        if (Field<ListBox>("Записи").SelectedItem is not ListBoxItem { Tag: SecretTitle { Name: "Deploy" } })
            throw new Exception("View switch lost selection");
        await Press("Закрыть карточку");
        await Press("Импорт");
        Field<ComboBox>("Куда импортировать").SelectedIndex = 1;
        var destination = Field<ComboBox>("Проект назначения");
        destination.IsDropDownOpen = true;
        await Task.Delay(120);
        var popup = destination.GetVisualDescendants().OfType<Avalonia.Controls.Primitives.Popup>().Single(p => p.IsOpen);
        var projectQuery = popup.Child.GetVisualDescendants().OfType<TextBox>().Single();
        projectQuery.Text = "MISS";
        await Idle();
        if (destination.ContainerFromIndex(0).IsVisible || !projectQuery.IsFocused) throw new Exception("Project dropdown search");
        projectQuery.Text = "sTRUct";
        await Idle();
        if (!destination.ContainerFromIndex(0).IsVisible) throw new Exception("Project dropdown search match");
        destination.IsDropDownOpen = false;
        await Idle();
        if (Field<ComboBox>("Проект назначения").SelectedItem is not StudioProject { Name: "Infrastructure" })
            throw new Exception("Current destination was not preselected");
        async Task PreviewAgain()
        {
            await Press("Выбрать файл…");
            await WaitFor(() => Active().GetVisualDescendants().OfType<TextBox>()
                .Any(c => AutomationProperties.GetName(c) == "Пароль базы KeePass"));
            Field<TextBox>("Пароль базы KeePass").Text = FolderTests.Password;
            await Press("Просмотреть");
            await WaitFor(() => Active().Title == "Предпросмотр импорта");
        }
        await PreviewAgain();
        var repeated = Field<ListBox>("Пропущенные записи (5)");
        if (repeated.Items.OfType<KeePassSkip>().Count(e => e.Reason == KeePassSkipReason.ExistingId) != 4)
            throw new Exception("Duplicate entries missing from KeePass preview");
        await Press("Отмена");
        Field<ComboBox>("Куда импортировать").SelectedIndex = 0;
        await Idle();
        Active().GetVisualDescendants().OfType<RadioButton>().Single(b => Equals(b.Content, "Заменить все секреты")).IsChecked = true;
        await PreviewAgain();
        if (Field<ListBox>("Пропущенные записи (1)").ItemCount != 1 ||
            Active().GetVisualDescendants().OfType<Button>().Any(b => b.Content is "Заменить все секреты" or "Импортировать") ||
            !Active().GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text == "Для частичного импорта выберите «Дополнить хранилище»."))
            throw new Exception("Partial replacement must have a read-only preview");
        await Press("Закрыть");
        var office = manager.AllTitles.Single(t => t.Name == "Office");
        var changed = FolderTests.FieldUpdate(directory, office.Id);
        window.ImportFilePicker = () => Task.FromResult(changed);
        Field<ComboBox>("Куда импортировать").SelectedIndex = 1;
        await PreviewAgain();
        const string mask = "••••••••••••";
        TextBox Cell(string label, bool incoming) =>
            Field<TextBox>("Infrastructure / Office · " + label + (incoming ? " · Из KeePass" : " · Сейчас в Studio"));
        async Task<Dictionary<string, CheckBox>> FieldOptions()
        {
            var list = Field<ListBox>("Записи с отличиями (1)");
            await WaitFor(() => list.GetVisualDescendants().OfType<CheckBox>().Count() == 4);
            var options = list.GetVisualDescendants().OfType<CheckBox>().ToDictionary(c => c.Content!.ToString()!);
            var text = list.GetVisualDescendants().OfType<TextBox>().ToArray();
            if (options.Values.Any(c => c.IsChecked == true) || text.Length != 8 ||
                text.Any(box => !box.IsReadOnly || box.IsUndoEnabled || box.Text is "sample" or "replacement-password") ||
                Cell("Логин", false).Text != "local-user" || Cell("Логин", true).Text != "incoming-user" ||
                Cell("URL", false).Text != "https://example.org/local" || Cell("URL", true).Text != "https://example.org/incoming" ||
                Cell("Заметка", false).Text != "local-note" || Cell("Заметка", true).Text != "incoming-note" ||
                Cell("Пароль", false).Text != mask || Cell("Пароль", true).Text != mask)
                throw new Exception("Incorrect or unmasked comparison values");
            return options;
        }
        var update = await FieldOptions();
        var local = Cell("Пароль", false);
        var incoming = Cell("Пароль", true);
        await Press("Показать · Infrastructure / Office · Пароль · Сейчас в Studio");
        if (local.Text != "sample" || incoming.Text != mask) throw new Exception("Revealed the wrong side");
        await Press("Показать · Infrastructure / Office · Пароль · Из KeePass");
        if (local.Text != "sample" || incoming.Text != "replacement-password") throw new Exception("Cannot compare passwords");
        await Press("Скрыть · Infrastructure / Office · Пароль · Сейчас в Studio");
        if (local.Text != mask || incoming.Text != "replacement-password" || update["Пароль"].IsChecked == true)
            throw new Exception("Password visibility affected selection or the other side");
        await Press("Скрыть · Infrastructure / Office · Пароль · Из KeePass");
        update["Логин"].IsChecked = true;
        update["Пароль"].IsChecked = true;
        update["Заметка"].IsChecked = true;
        update["Заметка"].IsChecked = false;
        await Idle();
        await Preview("folder-field-update");
        if (!Active().GetVisualDescendants().OfType<TextBlock>()
            .Any(t => t.Text == "Добавить записей: 0. Обновить: 1. Пропустить совпадений: 0."))
            throw new Exception("Wrong preview counts after selection");
        await Press("Показать · Infrastructure / Office · Пароль · Из KeePass");
        await Press("Отмена");
        if (incoming.Text != mask || manager.ReadValue(office.Id) != "sample" || manager.History(office.Id).Length != 0)
            throw new Exception("Cancelled field update applied");
        await PreviewAgain();
        update = await FieldOptions();
        update["Логин"].IsChecked = true;
        update["URL"].IsChecked = true;
        update["Заметка"].IsChecked = true;
        await Press("Импортировать");
        await WaitFor(() => Active() == window);
        if (manager.ReadValue(office.Id) != "sample" ||
            manager.Details(office.Id) is not { Login: "incoming-user", Service: "https://example.org/incoming", Note: "incoming-note" } ||
            manager.History(office.Id).Single().Fields.Length != 3)
            throw new Exception("Selected fields were not versioned together");
        await Press("Дерево");
        tree = Field<TreeView>("Дерево секретов");
        Field<TextBox>("Поиск записей").Text = "Test folder";
        await Idle();
        var branch = tree.GetVisualDescendants().OfType<TreeViewItem>().Single(i => i.Tag is SecretFolder { Name: "Test folder" });
        tree.SelectedItem = branch;
        await Idle();
        await Press("Изменить папку");
        Field<TextBox>("Название папки").Text = "Renamed";
        await Press("Сохранить");
        if (Field<TextBox>("Поиск записей").Text != "Test folder" || tree.ItemCount != 0)
            throw new Exception("Renaming a folder reset the search or kept stale matches");
        Field<TextBox>("Поиск записей").Text = "Renamed";
        await Idle();
        tree.SelectedItem = Folder(added.Id);
        await Idle();
        await Press("Удалить папку");
        await Press("Удалить");
        if (Field<TextBox>("Поиск записей").Text != "Renamed" || tree.ItemCount != 0)
            throw new Exception("Deleting a folder reset the search or kept stale matches");
        if (manager.Folders.Any(f => f.Id == added.Id) || manager.AllTitles.Length != 4 ||
            manager.Folders.Single(f => f.Id == added.ParentId).Entries.Length != 1) throw new Exception("Delete lost the entry");
        var secure = manager.SaveEntry(new ProjectSecret(new SecretTitle(Guid.Empty, "Infrastructure", "Private", SecretKind.Note),
            "old-secure-text"), []);
        var noteFile = Path.Combine(directory, "secure-comparison.kdbx");
        using (var db = KeePassXC.Kdbx.KdbxDatabase.Create(FolderTests.Password))
        {
            db.RootGroup.AddEntry(new KeePassXC.Kdbx.Entry { Uuid = secure.Id, Title = "Private", Notes = "new-secure-text" });
            db.SaveAs(noteFile);
        }
        window.ImportFilePicker = () => Task.FromResult(noteFile);
        await Press("Импорт");
        await PreviewAgain();
        var notes = Field<ListBox>("Записи с отличиями (1)");
        await WaitFor(() => notes.GetVisualDescendants().OfType<TextBox>().Count() == 2);
        var currentNote = Field<TextBox>("Infrastructure / Private · Текст заметки · Сейчас в Studio");
        var newNote = Field<TextBox>("Infrastructure / Private · Текст заметки · Из KeePass");
        if (currentNote.Text != mask || newNote.Text != mask) throw new Exception("Unmasked protected note");
        await Press("Показать · Infrastructure / Private · Текст заметки · Из KeePass");
        if (currentNote.Text != mask || newNote.Text != "new-secure-text") throw new Exception("Incorrect note disclosure");
        window.OnComputerLocked();
        await WaitFor(() => Active() == window && !manager.IsOpen);
        if (newNote.Text != mask) throw new Exception("Protected note left visible on session lock");
        Console.WriteLine("PASS: native import dialog, side-by-side comparison, masking, lock, folders and selection");
    }
}
