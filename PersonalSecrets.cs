using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;

namespace Skopka.Studio;

internal sealed partial class StudioWindow
{
    private static string KindName(SecretKind kind) => kind switch
    {
        SecretKind.Login => Ui.Text("Логин и пароль"),
        SecretKind.Token => Ui.Text("Токен / API-ключ"),
        SecretKind.Ssh => Ui.Text("SSH-ключ"),
        SecretKind.Age => "age (SOPS)",
        SecretKind.Note => Ui.Text("Защищённая заметка"),
        _ => throw new ArgumentOutOfRangeException(nameof(kind))
    };

    private static string ValueName(SecretKind kind) => kind switch
    {
        SecretKind.Login => Ui.Text("Пароль"),
        SecretKind.Ssh or SecretKind.Age => Ui.Text("Приватный ключ"),
        SecretKind.Note => Ui.Text("Текст заметки"),
        _ => Ui.Text("Токен / API-ключ")
    };

    private MenuFlyout NewSecretMenu(Action<SecretKind, KeyDraft?> open, Action<Func<Task>>? defer = null)
    {
        var menu = new MenuFlyout();
        foreach (var kind in new[] { SecretKind.Login, SecretKind.Token, SecretKind.Ssh, SecretKind.Age, SecretKind.Note })
        {
            var item = new MenuItem { Header = KindName(kind) };
            menu.Items.Add(item);
            void Bind(MenuItem choice, string? algorithm = null, bool import = false)
            {
                choice.Click += async (_, e) =>
                {
                    e.Handled = true;
                    menu.Hide();
                    async Task Start()
                    {
                        KeyDraft? draft = null;
                        if (kind is SecretKind.Ssh or SecretKind.Age)
                        {
                            if (import) draft = await ImportPrivateKey(kind);
                            else if (kind == SecretKind.Ssh)
                                draft = await Task.Run(() => new KeyDraft(SecretGenerator.Ssh(algorithm!), algorithm!));
                            else draft = new KeyDraft(await SecretGenerator.Age(), "X25519");
                            if (draft == null) { SetStatus(""); return; }
                        }
                        if (manager.IsOpen && !pendingSystemLock) open(kind, draft);
                    }
                    if (defer == null) await RunNavigation(Start);
                    else defer(Start);
                };
            }
            if (kind is not (SecretKind.Ssh or SecretKind.Age)) { Bind(item); continue; }
            foreach (var algorithm in kind == SecretKind.Ssh ? SecretGenerator.Algorithms : new[] { "X25519" })
            {
                var generate = new MenuItem { Header = Ui.Text("Сгенерировать") + " · " + algorithm };
                item.Items.Add(generate);
                Bind(generate, algorithm);
            }
            item.Items.Add(new Separator());
            var file = new MenuItem { Header = Ui.Text("Импорт из файла…") };
            item.Items.Add(file);
            Bind(file, import: true);
        }
        return menu;
    }

    private async Task<KeyDraft?> ImportPrivateKey(SecretKind kind)
    {
        var title = Ui.Text(kind == SecretKind.Ssh ? "Приватный ключ SSH" : "Файл с приватными ключами age");
        var path = await PickKeyFile(title);
        if (path == null || pendingSystemLock) return null;
        var draft = await ReadPrivateKey(kind, title, path);
        if (draft == null) return null;
        if (pendingSystemLock || !manager.IsOpen) return null;
        var existing = await manager.ExistingKey(kind, draft);
        if (pendingSystemLock || !manager.IsOpen) return null;
        if (existing != null)
        {
            await OpenExistingKeys([existing]);
            return null;
        }
        var names = manager.AllTitles.Select(t => t.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var fileName = Path.GetFileName(path);
        var name = fileName;
        for (int n = 2; names.Contains(name); n++) name = $"{fileName} ({n})";
        return draft with { FileName = name };
    }

    private async Task OpenExistingKeys(SecretTitle[] entries)
    {
        if (!manager.IsOpen || pendingSystemLock || entries.Length == 0) return;
        var dialog = PinWindow(Ui.Text("Ключ уже в контейнере"));
        var content = new StackPanel { Margin = new Thickness(24), Spacing = 16 };
        bool inSops = section == sopsNav;
        bool switchProject = inSops && !manager.AgeKeys.Any(t => t.Id == entries[0].Id);
        content.Children.Add(Label(Ui.Text(inSops ? (switchProject
            ? "Ключ уже сохранён в другом проекте. Перейти к этому проекту и выбрать ключ?"
            : "Ключ уже сохранён. Выбрать его для SOPS?") : entries.Length == 1
            ? "Такой ключ уже есть в «Моих секретах». Откроется существующая запись."
            : "Эти ключи уже есть в «Моих секретах». Выберите запись для открытия.")));
        var choices = new ComboBox { ItemsSource = entries, SelectedIndex = 0, HorizontalAlignment = HorizontalAlignment.Stretch };
        if (entries.Length == 1) content.Children.Add(Label(entries[0].ToString(), 17));
        else content.Children.Add(choices);
        var ok = new Button { Content = Ui.Text(inSops ? "Выбрать ключ" : "Открыть запись"), IsDefault = true };
        ok.Classes.Add("accent");
        ok.Click += (_, _) => dialog.Close(true);
        content.Children.Add(inSops ? Row(ok, new Button { Content = Ui.Text("Отмена"), IsCancel = true }) : ok);
        dialog.Content = content;
        pinDialog = dialog;
        try
        {
            if (!await dialog.ShowDialog<bool>(this) || pendingSystemLock || !manager.IsOpen) return;
        }
        finally { pinDialog = null; }
        if (pendingSystemLock || !manager.IsOpen) return;
        var selected = choices.SelectedItem as SecretTitle ?? entries[0];
        if (inSops)
        {
            if (switchProject)
            {
                manager.SelectProject(selected.Project.Length == 0 ? Guid.Empty :
                    manager.Projects.Single(p => p.Named(selected.Project)).Id);
                ResetNavigation();
                await ConfigurationTool();
            }
            RefreshProjects();
            refreshConfiguration?.Invoke(selected.Id);
        }
        else OpenSecretCard(selected);
    }

    private void OpenSecretCard(SecretTitle title)
    {
        ClearDocument();
        SelectSection(secretsNav);
        PersonalSecrets(title);
    }

    private async Task<KeyDraft?> ReadPrivateKey(SecretKind kind, string title, string path)
    {
        var data = await SecretGenerator.ReadKeyFile(path);
        try
        {
            if (pendingSystemLock) return null;
            var draft = await SecretGenerator.Import(data, kind);
            if (draft != null || pendingSystemLock) return draft;
            var password = MasterInput();
            InputTools(password, RevealButton(password));
            var ok = await ConfirmCredentialAsync(title, Ui.Text("Пароль файла ключа"), Ui.Text("Импортировать"),
                password, async value =>
                {
                    draft = await SecretGenerator.Import(data, kind, value);
                    if (draft == null) throw new InvalidDataException(Ui.Text("Неверный пароль или повреждённый ключ."));
                }, Ui.Text("Ключ будет расшифрован и сохранён в контейнере без пароля файла."));
            return ok ? draft : null;
        }
        finally { System.Security.Cryptography.CryptographicOperations.ZeroMemory(data); }
    }

    private Button LocalAction(string label, System.Action action, string? role = null) =>
        Action(label, () => { action(); return Task.CompletedTask; }, role);

    private static Grid Pair(Control left, Control right, string widths = "*,*")
    {
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions(widths), ColumnSpacing = 12 };
        grid.Children.Add(left);
        Grid.SetColumn(right, 1);
        grid.Children.Add(right);
        return grid;
    }

    private int secretPageSize = 20;
    private int secretSortColumn;
    private bool secretDescending;
    private bool secretTreeView;
    private Action<SecretTitle?>? refreshSecretList;

    private void RefreshSecretList(SecretTitle? changed = null)
    {
        if (refreshSecretList != null) refreshSecretList(changed);
        else PersonalSecrets(changed);
    }

    private sealed class SecretListData
    {
        public SecretTitle[] Titles { get; }
        public FolderIndex Folders { get; }
        public SecretLink[] Links { get; }
        public HashSet<Guid> Favorites { get; }
        public Dictionary<Guid, CopyFields> Fields { get; }
        public Dictionary<Guid, string[]> Tags { get; }
        public ILookup<Guid, StudioProject> Memberships { get; }
        public StudioProject Unassigned { get; }
        public Dictionary<Guid, StudioProject> Projects { get; }
        public Dictionary<string, StudioProject> ByName { get; }

        public SecretListData(SecretManager manager)
        {
            Titles = manager.AllTitles;
            Folders = new FolderIndex(manager.Folders);
            Links = manager.EntryLinks;
            (Favorites, Fields) = manager.ListMetadata;
            Tags = manager.TagIndex;
            var projects = manager.Projects;
            Memberships = Library.ByEntry(projects);
            Unassigned = StudioProject.Unassigned(Titles.Select(t => t.Id), [], projects);
            Projects = projects.Prepend(Unassigned).ToDictionary(p => p.Id);
            ByName = projects.ToDictionary(p => p.Name, StringComparer.OrdinalIgnoreCase);
        }
    }

    private void PersonalSecrets(SecretTitle? selected = null)
    {
        Page(Ui.Text("Мои секреты"), selected?.Id);
        LimitPageWidth(1820);
        var data = new SecretListData(manager);
        var kinds = new HashSet<SecretKind>();
        var chosenProjects = new HashSet<Guid>();
        var related = new CheckBox { Content = Ui.Text("Включая связанные"), VerticalAlignment = VerticalAlignment.Center };
        AutomationProperties.SetName(related, Ui.Text("Включая связанные"));
        ToolTip.SetTip(related, Ui.Text("Добавить связанные записи из других проектов (один уровень)"));
        var starred = new CheckBox { Content = Ui.Text("Избранное"), VerticalAlignment = VerticalAlignment.Center };
        var search = new TextBox { Watermark = Ui.Text("Поиск по названию, папке, проекту или тегу") };
        AutomationProperties.SetName(search, Ui.Text("Поиск записей"));
        ToolTip.SetTip(search, ShortcutTip(Ui.Text("Поиск записей"), Key.F));
        var list = new ListBox { MaxHeight = 210 };
        list.Classes.Add("records");
        AutomationProperties.SetName(list, Ui.Text("Записи"));
        var tree = new TreeView { MaxHeight = 500 };
        tree.Classes.Add("configuration");
        AutomationProperties.SetName(tree, Ui.Text("Дерево секретов"));
        var empty = Label("");
        var details = new StackPanel { Spacing = 12 };
        var right = new ScrollViewer { Content = CardContent(details), VerticalAlignment = VerticalAlignment.Top };
        var panes = new Grid { ColumnDefinitions = new ColumnDefinitions("*,0") };
        SecretTitle? opened = null;
        SecretKind? editingKind = null;
        bool syncing = false;
        var left = new StackPanel { Spacing = 12 };
        var import = SecretIcon("M11 2H13V12L17 8L18.5 9.5L12 16L5.5 9.5L7 8L11 12Z M3 14H5V20H19V14H21V22H3Z", Ui.Text("Импорт"));
        var export = SecretIcon(ExportIcon, Ui.Text("Экспорт"));
        var password = SecretIcon(GeneratePath, Ui.Text("Генератор паролей"));
        var add = SecretIcon("M10.5 2H13.5V10.5H22V13.5H13.5V22H10.5V13.5H2V10.5H10.5Z", Ui.Text("Добавить запись"));
        var newFolder = SecretIcon(AddFolderGlyph, Ui.Text("Новая папка"));
        var toolbar = Row(import, export, password, newFolder, add);
        toolbar.VerticalAlignment = VerticalAlignment.Center;
        var title = body.Children[0];
        body.Children.RemoveAt(0);
        var heading = Pair(title, toolbar, "*,Auto");
        heading.HorizontalAlignment = HorizontalAlignment.Left;
        body.Children.Add(heading);
        AutomationProperties.SetName(starred, Ui.Text("Избранное"));
        var tableView = SecretIcon("M2 3H22V21H2Z M4 8V12H9V8Z M11 8V12H20V8Z M4 14V19H9V14Z M11 14V19H20V14Z", Ui.Text("Таблица"));
        var treeView = SecretIcon("M2 2H10V8H7V11H14V9H22V15H14V13H7V18H14V16H22V22H14V20H5V8H2Z", Ui.Text("Дерево"));
        var views = Row(tableView, treeView);
        views.Spacing = 2;
        left.Children.Add(Pair(search, Row(starred, views), "*,Auto"));
        var chosenTags = new HashSet<string>(SecretTags.Comparer);
        var tagFilter = new Decorator();
        var projectFilter = new Decorator();
        var activeTags = new ContentControl { HorizontalContentAlignment = HorizontalAlignment.Stretch };
        var active = manager.CurrentProject;
        if (active != null) chosenProjects.Add(active.Id);
        string ProjectName(SecretTitle item) => data.Memberships[item.Id].FirstOrDefault(p => chosenProjects.Contains(p.Id))?.Name
            ?? (item.Project.Length == 0 ? data.Unassigned.Name : item.Project);
        int page = 0;
        var size = new ComboBox { ItemsSource = new[] { 20, 50, 100 }, SelectedItem = secretPageSize, MinWidth = 78 };
        AutomationProperties.SetName(size, Ui.Text("Записей на странице"));
        var summary = Label("", 13);
        summary.VerticalAlignment = VerticalAlignment.Center;
        summary.TextAlignment = TextAlignment.Center;
        summary.MinWidth = 22;
        AutomationProperties.SetName(summary, Ui.Text("Номер страницы"));
        var back = SecretIcon("M14 3L5 12L14 21L16 19L9 12L16 5Z", Ui.Text("Предыдущая страница"));
        var forward = SecretIcon("M8 3L17 12L8 21L6 19L13 12L6 5Z", Ui.Text("Следующая страница"));
        var caption = Label(Ui.Text("На странице"), 13);
        caption.VerticalAlignment = VerticalAlignment.Center;
        var pager = Pair(Row(caption, size), Row(back, summary, forward), "*,Auto");
        pager.Margin = new Thickness(12, 0, 4, 0);
        var headers = new[] { Ui.Text("Название"), Ui.Text("Проект"), Ui.Text("Тип"), Ui.Text("Теги") };
        var header = ColumnGrid();
        header.Margin = new Thickness(14, 0, 8, 0);
        var addChild = SecretIcon(AddFolderGlyph, Ui.Text("Новая вложенная папка"));
        var renameFolder = SecretIcon(EditPath, Ui.Text("Изменить папку"));
        var deleteFolder = SecretIcon(TrashPath, Ui.Text("Удалить папку"));
        var folderCaption = new TextBlock { TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center };
        var folderActions = Pair(folderCaption, Row(addChild, renameFolder, deleteFolder), "*,Auto");
        folderActions.IsVisible = false;
        folderActions.Margin = new Thickness(12, 0, 4, 0);
        SecretFolder? selectedFolder = null;
        void SelectFolder(SecretFolder? value)
        {
            selectedFolder = value;
            folderActions.IsVisible = value != null;
            folderCaption.Text = value == null ? "" : data.Folders.Path(value.Id);
        }
        for (int i = 0; i < headers.Length; i++)
        {
            int index = i;
            var button = new Button { Padding = new Thickness(0, 3), HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Left, FontSize = 13, FontWeight = FontWeight.SemiBold };
            button.Classes.Add("footerTool");
            AutomationProperties.SetName(button, headers[i]);
            button.Click += (_, _) =>
            {
                secretDescending = secretSortColumn == index && !secretDescending;
                secretSortColumn = index;
                Filter();
            };
            Grid.SetColumn(button, index);
            header.Children.Add(button);
        }
        var kindFilter = MultiFilter(Ui.Text("Фильтр по типу"), Ui.Text("Все типы"), Ui.Text("Типы"),
            Enum.GetValues<SecretKind>(), kinds, KindName, k => Label(KindName(k)), () => Filter());
        Button ProjectFilter()
        {
            var button = MultiFilter(Ui.Text("Фильтр по проекту"), active?.Name ?? Ui.Text("Все проекты"), Ui.Text("Проекты"),
                data.Projects.Keys, chosenProjects, id => data.Projects[id].Name,
                id => Pair(ColorDot(data.Projects[id].Color), Label(data.Projects[id].Name), "Auto,*"),
                () => Filter(), Ui.Text("Найти проект"));
            button.IsEnabled = active == null;
            if (active != null) ToolTip.SetTip(button, active.Name);
            return button;
        }
        projectFilter.Child = ProjectFilter();
        Button TagFilter() => MultiFilter(Ui.Text("Фильтр по тегам"), Ui.Text("Теги"), Ui.Text("Теги"),
            SecretTags.All(data.Tags.Values.Append(chosenTags.ToArray())), chosenTags, tag => tag,
            tag => TagBadge(tag), () => Filter(), Ui.Text("Найти тег"), activeTags);
        tagFilter.Child = TagFilter();
        var filters = new Grid { ColumnDefinitions = new ColumnDefinitions("1.1*,1.4*,1*,Auto"), ColumnSpacing = 8 };
        foreach (var control in new Control[] { kindFilter, projectFilter, tagFilter, related })
        {
            Grid.SetColumn(control, filters.Children.Count);
            filters.Children.Add(control);
        }
        left.Children.Add(filters);
        left.Children.Add(activeTags);
        addChild.Click += async (_, _) => { if (selectedFolder is { } f) await RunNavigation(() => ManageFolder(null, f.Id, f.ProjectId)); };
        renameFolder.Click += async (_, _) => { if (selectedFolder is { } f) await RunNavigation(() => ManageFolder(f, null, f.ProjectId)); };
        deleteFolder.Click += async (_, _) => { if (selectedFolder is { } f) await RunNavigation(() => RemoveFolder(f)); };
        var table = CardContent(header, list, folderActions, tree, empty, pager);
        table.Padding = new Thickness(8, 10);
        left.Children.Add(table);
        panes.Children.Add(left);
        panes.Children.Add(right);
        Guid? TreeProject() => secretTreeView ? (tree.SelectedItem as TreeViewItem)?.Tag switch
        {
            SecretFolder f => f.ProjectId,
            StudioProject p => p.Id,
            _ => null
        } : null;
        newFolder.Click += async (_, _) => await RunNavigation(() => ManageFolder(null, selectedFolder?.Id, TreeProject() ?? active?.Id));
        void SwitchView(bool showTree)
        {
            if (showTree == secretTreeView) return;
            secretTreeView = showTree;
            Filter(page, revealOpened: true);
        }
        tableView.Click += (_, _) => SwitchView(false);
        treeView.Click += (_, _) => SwitchView(true);
        import.Click += async (_, _) => await RunNavigation(() => StartTransfer(ImportDialog));
        export.Click += async (_, _) => await RunAction(() => StartTransfer(ExportDialog));
        add.Flyout = NewSecretMenu((kind, key) => Edit(null, null, kind, key));
        ToolTip.SetTip(add, ShortcutTip(Ui.Text("Добавить запись"), Key.N));
        ToolTip.SetTip(password, ShortcutTip(Ui.Text("Генератор паролей"), Key.G));
        BindShortcut(panes, Key.N, () =>
        {
            if (manager.IsOpen && !add.Flyout.IsOpen) add.Flyout.ShowAt(add);
            return Task.CompletedTask;
        });
        BindShortcut(panes, Key.F, async () =>
        {
            if (!left.IsVisible) await CloseCard();
            if (left.IsVisible) FocusSearch(search);
        });
        Task OpenGenerator() => RunAction(async () =>
        {
            var generated = await GeneratePassword(standalone: true);
            SetStatus("");
            if (generated == null || !manager.IsOpen || pendingSystemLock) return;
            if (hasChanges?.Invoke() == true && !await ConfirmDiscard()) return;
            Edit(null, null, SecretKind.Login, null, generated);
        });
        password.Click += async (_, _) => await OpenGenerator();
        void Layout()
        {
            double width = panes.Bounds.Width;
            bool wide = width >= 1060;
            bool showing = editingKind != null || opened != null;
            left.IsVisible = wide || !showing;
            right.IsVisible = showing;
            double cardWidth = Math.Min(width, 560);
            double listWidth = wide && showing ? width - cardWidth - 20 : Math.Min(width, 1240);
            double firstWidth = !wide && showing ? cardWidth : listWidth;
            heading.Width = firstWidth;
            panes.ColumnDefinitions[0].Width = new GridLength(firstWidth);
            panes.ColumnDefinitions[1].Width = new GridLength(wide && showing ? cardWidth : 0);
            panes.ColumnSpacing = wide && showing ? 20 : 0;
            Grid.SetColumn(right, wide ? 1 : 0);
            list.MaxHeight = Math.Max(140, work.Bounds.Height - 306);
            tree.MaxHeight = Math.Max(140, work.Bounds.Height - 250);
            right.MaxHeight = Math.Max(300, work.Bounds.Height - 130);
        }
        void Resize(object? sender, SizeChangedEventArgs args) => Layout();
        panes.SizeChanged += Resize;
        // Auto-repeat must not write multiple revisions or affect the next row in a filtered list.
        bool favoriteHeld = false;
        void ReleaseFavorite(object? sender, KeyEventArgs e)
        {
            if (e.Key == Key.D) favoriteHeld = false;
        }
        void ResetFavorite(object? sender, EventArgs e) => favoriteHeld = false;
        async void EntryShortcut(object? sender, KeyEventArgs e)
        {
            if (!ShortcutsAvailable || !manager.IsOpen || !panes.IsEffectivelyVisible) return;
            bool copyLogin = e.Key == Key.C && e.KeyModifiers == (PrimaryModifier | KeyModifiers.Shift);
            if (!copyLogin && e.KeyModifiers != PrimaryModifier) return;
            if (e.Key == Key.G && editingKind != SecretKind.Login)
            {
                e.Handled = true;
                await OpenGenerator();
                return;
            }
            if (e.Key == Key.D)
            {
                if (favoriteHeld) { e.Handled = true; return; }
                favoriteHeld = true;
            }
            if (returnToCard != null || e.Key is not (Key.C or Key.U or Key.E or Key.D)) return;
            var hovered = list.IsEffectivelyVisible && list.IsPointerOver
                ? list.Items.OfType<ListBoxItem>().FirstOrDefault(row => row.IsPointerOver)?.Tag as SecretTitle
                : null;
            if (e.Key == Key.C && e.Source is TextBox box && (box.SelectionStart != box.SelectionEnd ||
                !box.IsReadOnly && (box != search || hovered == null))) return;
            if ((hovered ?? opened) is not { } item) return;
            if (e.Key == Key.E)
            {
                e.Handled = true;
                await RunAction(() => { Edit(item, null, item.Kind, null); return Task.CompletedTask; });
                return;
            }
            if (e.Key == Key.D)
            {
                e.Handled = true;
                await RunAction(() =>
                {
                    bool favorite = manager.ToggleFavorite(item.Id);
                    if (favorite) data.Favorites.Add(item.Id);
                    else data.Favorites.Remove(item.Id);
                    Filter(page, saved: opened?.Id == item.Id ? item : null);
                    SetStatus(Ui.Text(favorite ? "Добавлено в избранное." : "Удалено из избранного."));
                    return Task.CompletedTask;
                });
                return;
            }
            if (item.Kind is not (SecretKind.Login or SecretKind.Token) || copyLogin && item.Kind != SecretKind.Login) return;

            e.Handled = true;
            await RunAction(async () =>
            {
                var (value, missing) = e.Key == Key.U ? (manager.Details(item.Id).Service, "У записи нет URL.") :
                    copyLogin ? (manager.Details(item.Id).Login, "У записи нет логина.") :
                    (manager.ReadValue(item.Id), "У записи нет пароля.");
                if (value.Length == 0) SetStatus(Ui.Text(missing));
                else await CopyText(value, suggestBase64: true);
            });
        }
        panes.AttachedToVisualTree += (_, _) =>
        {
            work.SizeChanged += Resize;
            AddHandler(KeyDownEvent, EntryShortcut, RoutingStrategies.Tunnel);
            AddHandler(KeyUpEvent, ReleaseFavorite, RoutingStrategies.Tunnel, true);
            Deactivated += ResetFavorite;
        };
        panes.DetachedFromVisualTree += (_, _) =>
        {
            work.SizeChanged -= Resize;
            RemoveHandler(KeyDownEvent, EntryShortcut);
            RemoveHandler(KeyUpEvent, ReleaseFavorite);
            Deactivated -= ResetFavorite;
        };
        body.Children.Add(panes);
        void SyncSelection()
        {
            syncing = true;
            try
            {
                if (opened == null || (tree.SelectedItem as TreeViewItem)?.Tag is not SecretTitle t || t.Id != opened.Id)
                {
                    tree.SelectedItem = null;
                    SelectFolder(null);
                }
                list.SelectedItem = opened == null ? null : list.Items.OfType<ListBoxItem>()
                    .FirstOrDefault(row => row.Tag is SecretTitle item && item.Id == opened.Id);
            }
            finally { syncing = false; }
        }
        void ResetCard(SecretTitle? item, SecretKind? edit)
        {
            hasChanges = null;
            editingKind = edit;
            opened = item;
            SyncSelection();
            right.Offset = default;
            details.Children.Clear();
            work.Offset = default;
            Layout();
            SetStatus("");
        }
        void Display(SecretTitle? item)
        {
            returnToCard = null;
            RememberPage(item?.Id);
            ResetCard(item, null);
            if (item != null && manager.IsOpen)
                ShowSecret(details, item, Display, current => Edit(current, null, current.Kind, null),
                    (kind, key, child) => Edit(null, item, kind, key, newAsChild: child), CloseCard, moved: Saved);
        }
        displayEntry = Display;
        refreshSecretList = RefreshList;
        Task CloseCard() => RunNavigation(() => { Display(null); return Task.CompletedTask; });
        void Edit(SecretTitle? current, SecretTitle? parent, SecretKind kind, KeyDraft? key, string? generated = null, bool newAsChild = true)
        {
            returnToCard = () => Display(current ?? parent);
            var initial = current == null ? selectedFolder?.Id : null;
            var project = TreeProject() is Guid id ? (id == Guid.Empty ? "" : data.Projects[id].Name) : manager.NewEntryProject;
            ResetCard(null, kind);
            EditSecret(details, current?.Project ?? project, current, parent,
                kind, key, () => Display(current ?? parent), generated, CloseCard, Saved,
                newAsChild: newAsChild, initialFolder: initial);
        }
        void RefreshList(SecretTitle? changed)
        {
            data = new SecretListData(manager);
            var current = manager.CurrentProject;
            if (active?.Id != current?.Id) chosenProjects.Clear();
            active = current;
            if (active != null) chosenProjects.Add(active.Id);
            chosenProjects.IntersectWith(data.Projects.Keys);
            projectFilter.Child = ProjectFilter();
            tagFilter.Child = TagFilter();
            RefreshProjects();
            if (revealSecretFolder != null || editingKind != null && changed == null) Display(null);
            Filter(page, saved: changed ?? opened);
        }
        void Saved(SecretTitle saved)
        {
            RefreshList(saved);
            SetStatus(Ui.Text("Запись сохранена."));
        }
        EnableSecretDrag(tree, panes, (entry, projectId, folderId) => RunNavigation(() =>
        {
            if (!manager.IsOpen || !tree.IsEffectivelyVisible) return Task.CompletedTask;
            manager.MoveToFolder(entry.Id, projectId, folderId);
            data = new SecretListData(manager);
            if (editingKind != null) Display(null);
            Filter(page, saved: opened?.Id == entry.Id ? entry : null, moved: (entry.Id, projectId));
            SetStatus(Ui.Text("Запись сохранена."));
            return Task.CompletedTask;
        }));
        void Filter(int requested = 0, bool revealOpened = false, SecretTitle? saved = null,
            (Guid Entry, Guid Project)? moved = null)
        {
            if (!manager.IsOpen) return;
            for (int i = 0; i < headers.Length; i++)
                ((Button)header.Children[i]).Content = headers[i] + (i == secretSortColumn ? (secretDescending ? "  ↓" : "  ↑") : "");
            string Key(SecretTitle item) => secretSortColumn switch
            {
                1 => ProjectName(item),
                2 => KindName(item.Kind),
                3 => string.Join(", ", data.Tags[item.Id]),
                _ => item.Name
            };
            var scope = chosenProjects.Count == 0 ? null : chosenProjects.SelectMany(id => data.Projects[id].Entries).ToHashSet();
            related.IsEnabled = scope != null;
            if (scope != null && related.IsChecked == true)
            {
                // Expand from the original membership only, never from a newly added link.
                var neighbors = data.Links.Where(link => scope.Contains(link.First) || scope.Contains(link.Second))
                    .SelectMany(link => new[] { link.First, link.Second }).ToArray();
                scope.UnionWith(neighbors);
            }
            var term = search.Text?.Trim() ?? "";
            bool Matches(string text) => text.Contains(term, StringComparison.OrdinalIgnoreCase);
            var filtered = data.Titles.Where(t => scope == null || scope.Contains(t.Id))
                .Where(t => kinds.Count == 0 || kinds.Contains(t.Kind))
                .Where(t => chosenTags.Count == 0 || chosenTags.Overlaps(data.Tags[t.Id]))
                .Where(t => starred.IsChecked != true || data.Favorites.Contains(t.Id))
                .Where(t => term.Length == 0 || Matches(t.Name) || data.Tags[t.Id].Any(Matches) ||
                    data.Memberships[t.Id].Any(p => Matches(p.Name) || (data.Folders.FolderFor(p.Id, t.Id) is Guid f && Matches(data.Folders.Path(f)))));
            var comparer = StringComparer.CurrentCultureIgnoreCase;
            var sorted = (secretDescending ? filtered.OrderByDescending(Key, comparer) : filtered.OrderBy(Key, comparer))
                .ThenBy(t => t.Name, comparer).ThenBy(ProjectName, comparer).ThenBy(t => t.Id).ToArray();
            int last = Math.Max(0, sorted.Length - 1) / secretPageSize;
            if ((selected ?? (revealOpened ? opened : null)) is { } target)
                requested = Array.FindIndex(sorted, t => t.Id == target.Id) / secretPageSize;
            page = Math.Clamp(requested, 0, last);
            // Re-read the card from the filtered result, closing it if it disappeared.
            if (saved != null) selected = sorted.FirstOrDefault(t => t.Id == saved.Id);
            int start = page * secretPageSize;
            back.IsEnabled = page > 0;
            forward.IsEnabled = page < last;
            tableView.Classes.Set("activeGroup", !secretTreeView);
            treeView.Classes.Set("activeGroup", secretTreeView);
            header.IsVisible = !secretTreeView;
            pager.IsVisible = !secretTreeView && sorted.Length > 0;
            summary.Text = (page + 1).ToString();
            var rows = sorted.Skip(start).Take(secretTreeView ? 0 : secretPageSize).Select(t =>
                {
                    var project = ProjectName(t);
                    var owner = data.ByName.GetValueOrDefault(project, data.Unassigned);
                    // Keep the displayed project first in the stripe and hover list.
                    StudioProject[] shown = chosenProjects.Count == 1 || owner.Id == Guid.Empty
                        ? [owner]
                        : [owner, .. data.Memberships[t.Id].Where(p => p.Id != owner.Id)];
                    var copyLabel = Ui.Text("Копировать") + " · " + t.Name;
                    var copy = SecretIcon(CopyPath, copyLabel);
                    if (t.Kind is SecretKind.Login or SecretKind.Token)
                    {
                        var tip = RowCopyTip(copyLabel, t.Kind, data.Fields[t.Id]);
                        ToolTip.SetTip(copy, tip);
                        ToolTip.AddToolTipOpeningHandler(copy, (_, _) =>
                            ToolTip.SetTip(copy, returnToCard == null ? tip : copyLabel));
                    }
                    var menu = new MenuFlyout();
                    copy.ContextFlyout = menu;
                    copy.Click += (_, e) =>
                    {
                        e.Handled = true;
                        if (!manager.IsOpen || busy) return;
                        menu.Items.Clear();
                        foreach (var field in EntryFields(t).Where(f => f.Text != null || f.Protected.HasValue))
                        {
                            var option = new MenuItem { Header = field.Name };
                            if (field.Shortcut != null && returnToCard == null)
                                ToolTip.SetTip(option, ShortcutTip(field.Name, field.Shortcut));
                            option.Click += async (_, _) => await RunAction(() => CopyField(t, field));
                            menu.Items.Add(option);
                        }
                        if (menu.Items.Count > 0) menu.ShowAt(copy);
                    };
                    copy.DetachedFromVisualTree += (_, _) => menu.Hide();
                    var actions = Row(copy, DeleteButton(t));
                    actions.Spacing = 2;
                    return new ListBoxItem
                    {
                        Tag = t, HorizontalContentAlignment = HorizontalAlignment.Stretch,
                        BorderThickness = new Thickness(4, 0, 0, 0), BorderBrush = ProjectStripe(shown),
                        Padding = new Thickness(10, 4, 8, 4),
                        Content = SecretColumns((data.Favorites.Contains(t.Id) ? "★  " : "") + t.Name,
                            ProjectCell(shown, t.Id, data.Folders), KindName(t.Kind), data.Tags[t.Id], actions)
                    };
                }).ToArray();
            syncing = true;
            try
            {
                list.ItemsSource = rows;
                list.IsVisible = rows.Length > 0;
                SelectFolder(null);
                if (secretTreeView)
                {
                    bool filtering = term.Length != 0 || chosenTags.Count > 0 || kinds.Count > 0 || starred.IsChecked == true;
                    PopulateSecretTree(tree, sorted, data.Folders, data.Projects, data.Memberships, chosenProjects,
                        data.Favorites, filtering, moved?.Entry ?? (selected ?? opened)?.Id, moved?.Project);
                }
                else tree.ItemsSource = null;
                tree.IsVisible = secretTreeView && tree.ItemCount > 0;
                empty.IsVisible = !tree.IsVisible && !list.IsVisible;
            }
            finally { syncing = false; }
            empty.Text = data.Titles.Length == 0 ? Ui.Text("Добавьте первую запись.") : Ui.Text("Подходящих записей нет.");
            if (revealSecretFolder != null)
            {
                revealSecretFolder = null;
                SelectFolder((tree.SelectedItem as TreeViewItem)?.Tag as SecretFolder);
            }
            else if (selected != null || saved != null)
            {
                Display(selected);
                selected = null;
            }
            else SyncSelection();
            if (list.SelectedItem != null) list.ScrollIntoView(list.SelectedItem);
        }
        back.Click += (_, _) => Filter(page - 1);
        forward.Click += (_, _) => Filter(page + 1);
        size.SelectionChanged += (_, _) =>
        {
            if (size.SelectedItem is not int count || count == secretPageSize) return;
            int first = page * secretPageSize;
            secretPageSize = count;
            Filter(first / count);
        };
        Layout();
        list.SelectionChanged += async (_, _) =>
        {
            if (syncing || list.SelectedItem is not ListBoxItem { Tag: SecretTitle item }) return;
            if (busy) { SyncSelection(); return; }
            if (hasChanges?.Invoke() == true)
            {
                SyncSelection();
                await RunNavigation(() => { Display(item); return Task.CompletedTask; });
            }
            else Display(item);
        };
        tree.SelectionChanged += async (_, _) =>
        {
            if (syncing) return;
            var tag = (tree.SelectedItem as TreeViewItem)?.Tag;
            SelectFolder(tag as SecretFolder);
            if (tag is not SecretTitle item) return;
            if (busy) { SyncSelection(); return; }
            if (hasChanges?.Invoke() == true)
            {
                var node = tree.SelectedItem;
                SyncSelection();
                await RunNavigation(() =>
                {
                    syncing = true;
                    try { tree.SelectedItem = node; }
                    finally { syncing = false; }
                    Display(item);
                    return Task.CompletedTask;
                });
            }
            else Display(item);
        };
        related.IsCheckedChanged += (_, _) => Filter();
        starred.IsCheckedChanged += (_, _) => Filter();
        search.TextChanged += (_, _) => Filter();
        Filter();
    }

    private const string ExportIcon = "M11 16V6L7 10L5.5 8.5L12 2L18.5 8.5L17 10L13 6V16Z M3 14H5V20H19V14H21V22H3Z";
    private const string CopyPath = "M3 2H15V5H13V4H5V16H6V18H3Z M8 7H21V22H8Z M10 9V20H19V9Z";
    private const string TrashPath = "M3 5H21V7H3Z M9 2H15V4H9Z M5 8H7V20H17V8H19V22H5Z M9 9H11V18H9Z M13 9H15V18H13Z";
    private const string EditPath = "M3 16L15 4L20 9L8 21H3Z M17 2L19 0L24 5L22 7Z";
    private const string EyePath = "M1 12 Q12 -4 23 12 Q12 28 1 12Z M4 12 Q12 0 20 12 Q12 24 4 12Z M9 12 A3 3 0 1 0 15 12 A3 3 0 1 0 9 12Z";
    private const string HiddenPath = "M1 3L3 1L23 21L21 23Z M2 12Q4 8 6 8L8 10L5 12Q9 17 13 17L15 19Q7 21 2 12Z M9 5Q17 3 23 12L19 17L17 15L20 12Q16 7 11 7Z";
    private const string Mask = "••••••••••••";

    private static Grid ColumnGrid() => new() { ColumnDefinitions = new ColumnDefinitions("1.3*,1*,1.05*,1.55*,70"), ColumnSpacing = 10 };

    private static IBrush ProjectStripe(StudioProject[] projects)
    {
        if (projects.Length == 1) return Brush.Parse(projects[0].Color);
        var stripe = new LinearGradientBrush
        {
            StartPoint = RelativePoint.TopLeft,
            EndPoint = new RelativePoint(0, 1, RelativeUnit.Relative)
        };
        // Paired stops at each boundary give solid, equally sized segments.
        for (int i = 0; i < projects.Length; i++)
        {
            var color = Color.Parse(projects[i].Color);
            stripe.GradientStops.Add(new GradientStop(color, (double)i / projects.Length));
            stripe.GradientStops.Add(new GradientStop(color, (double)(i + 1) / projects.Length));
        }
        return stripe;
    }

    private static TextBlock TableLabel(string text, int size = 14)
    {
        var label = Label(text, size);
        label.VerticalAlignment = VerticalAlignment.Center;
        label.TextWrapping = TextWrapping.NoWrap;
        label.TextTrimming = TextTrimming.CharacterEllipsis;
        return label;
    }

    private static Control ProjectCell(StudioProject[] projects, Guid entry, FolderIndex index)
    {
        var primary = projects[0];
        string Location(StudioProject project) => index.FolderFor(project.Id, entry) is Guid folder
            ? project.Name + " › " + index.Path(folder) : project.Name;
        Control content = TableLabel(primary.Name);
        if (projects.Length > 1)
        {
            var count = TableLabel("+" + (projects.Length - 1), 12);
            count.FontWeight = FontWeight.SemiBold;
            var heading = Pair(content, count, "*,Auto");
            heading.ColumnSpacing = 6;
            heading.HorizontalAlignment = HorizontalAlignment.Left;
            content = heading;
        }
        if (index.FolderFor(primary.Id, entry) is Guid id)
        {
            var location = TableLabel(index[id].Name, 12);
            location.Classes.Add("secondary");
            content = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Children = { content, location } };
        }
        if (projects.Length == 1) ToolTip.SetTip(content, Location(primary));
        else
        {
            var tip = new StackPanel { Spacing = 6, MaxWidth = 360 };
            foreach (var project in projects)
                tip.Children.Add(Pair(ColorDot(project.Color), Label(Location(project), 14), "Auto,*"));
            ToolTip.SetTip(content, tip);
            AutomationProperties.SetName(content, string.Join(", ", projects.Select(Location)));
        }
        return content;
    }

    private static Grid SecretColumns(string name, Control project, string type, string[] tags, Control actions)
    {
        var row = ColumnGrid();
        var title = TableLabel(name);
        var kind = TableLabel(type);
        ToolTip.SetTip(title, name);
        ToolTip.SetTip(kind, type);
        Grid.SetColumn(project, 1);
        Grid.SetColumn(kind, 2);
        row.Children.Add(title);
        row.Children.Add(project);
        row.Children.Add(kind);
        var badges = TableTags(tags);
        Grid.SetColumn(badges, 3);
        row.Children.Add(badges);
        Grid.SetColumn(actions, 4);
        row.Children.Add(actions);
        return row;
    }

    private static Button SecretIcon(string path, string hint)
    {
        var button = new Button { Content = Glyph(path), Width = 34, Height = 34, Padding = new Thickness(0),
            HorizontalContentAlignment = HorizontalAlignment.Center, VerticalContentAlignment = VerticalAlignment.Center };
        button.Classes.Add("footerTool");
        ToolTip.SetTip(button, hint);
        AutomationProperties.SetName(button, hint);
        return button;
    }

    private Button DeleteButton(SecretTitle title)
    {
        var button = SecretIcon(TrashPath, Ui.Text("Удалить") + " · " + title.Name);
        button.Click += async (_, _) => await RunNavigation(async () =>
        {
            if (!manager.IsOpen) return;
            var dialog = PinWindow(Ui.Text("Удалить запись"));
            var remove = new Button { Content = Ui.Text("Удалить") };
            remove.Classes.Add("danger");
            var cancel = new Button { Content = Ui.Text("Отмена"), IsCancel = true, IsDefault = true };
            remove.Click += (_, _) => dialog.Close(true);
            cancel.Click += (_, _) => dialog.Close(false);
            var files = title.Kind == SecretKind.Age ? manager.AttachedFiles(title.Id) : [];
            var detach = new CheckBox { Content = Ui.Text("Удалить файлы из проекта") };
            var erase = new CheckBox { Content = Ui.Text("Удалить файлы с диска"), IsEnabled = false };
            var panel = new StackPanel { Margin = new Thickness(24), Spacing = 12, Children = {
                Label(title.ToString(), 19), Label(title.Kind == SecretKind.Age
                    ? Ui.Text("Удалить ключ age? Без копии ключа вы можете потерять доступ к файлам SOPS.")
                    : Ui.Text("Удалить эту запись? Связанные записи сохранятся.")) } };
            if (files.Length != 0)
            {
                dialog.Width = 560;
                panel.Children.Add(Label(Ui.Text("К этому ключу привязаны файлы:") + " " + files.Length));
                panel.Children.Add(new ScrollViewer { MaxHeight = 165, Content = Label(string.Join("\n", files), 14) });
                var note = Label(Ui.Text("Файлы останутся в проекте с выключенным режимом SOPS. Содержимое не изменится."), 14);
                detach.IsCheckedChanged += (_, _) =>
                {
                    erase.IsEnabled = detach.IsChecked == true;
                    if (!erase.IsEnabled) erase.IsChecked = false;
                    note.IsVisible = !erase.IsEnabled;
                };
                panel.Children.Add(detach);
                panel.Children.Add(erase);
                panel.Children.Add(note);
            }
            panel.Children.Add(Row(remove, cancel));
            dialog.Content = panel;
            pinDialog = dialog;
            try
            {
                if (!await dialog.ShowDialog<bool>(this) || pendingSystemLock || !manager.IsOpen) return;
            }
            finally { pinDialog = null; SetStatus(""); }
            var deleting = erase.IsChecked == true && detach.IsChecked == true;
            if (deleting && !await ConfirmDiscard(message: Ui.Text("Безвозвратно удалить с диска все перечисленные файлы вместе с ключом?"),
                    title: Ui.Text("Удалить файлы с диска"))) return;
            var failed = manager.DeleteEntry(title.Id, detach.IsChecked == true, deleting ? files : []);
            ForgetConfigurationKey(title.Id, files, deleting ? files.Except(failed, FileComparison).ToArray() : []);
            RefreshSecretList();
            if (failed.Length != 0) SetStatus(Ui.Text("Ключ удалён. Не удалось удалить с диска:") + " " + string.Join(", ", failed), error: true);
        });
        return button;
    }

    private static string RowCopyTip(string label, SecretKind kind, CopyFields fields)
    {
        var hints = new List<string> { label };
        if (fields.HasValue) hints.Add(ShortcutTip(ValueName(kind), Key.C));
        if (kind == SecretKind.Login && fields.HasLogin) hints.Add(ShortcutTip(Ui.Text("Логин"), Key.C, true));
        if (fields.HasService) hints.Add(ShortcutTip(Ui.Text("Сервис / URL"), Key.U));
        return string.Join(Environment.NewLine, hints);
    }

    private sealed record EntryField(string Name, string? Text, SecretField? Protected = null, string? Shortcut = null);

    private IEnumerable<EntryField> EntryFields(SecretTitle title) =>
        EntryFields(title, manager.Details(title.Id), title.Kind != SecretKind.Login || manager.HasValue(title.Id, SecretField.Value),
            manager.HasValue(title.Id, SecretField.Passphrase), manager.HasValue(title.Id, SecretField.PrivateNote),
            title.Kind == SecretKind.Login && manager.HasValue(title.Id, SecretField.TotpKey));

    private static IEnumerable<EntryField> EntryFields(SecretTitle title, SecretDetails info, bool hasValue, bool phrase, bool note, bool otp)
    {
        bool credential = title.Kind is SecretKind.Login or SecretKind.Token;
        if (info.Login.Length > 0) yield return new(Ui.Text("Логин"), info.Login,
            Shortcut: title.Kind == SecretKind.Login ? ShortcutName(Key.C, true) : null);
        if (info.Algorithm.Length > 0) yield return new(Ui.Text("Алгоритм"), info.Algorithm);
        if (info.PublicKey.Length > 0) yield return new(Ui.Text("Публичный ключ"), info.PublicKey);
        else if (title.Kind is SecretKind.Ssh or SecretKind.Age) yield return new(Ui.Text("Публичный ключ"), null);
        if (hasValue) yield return new(ValueName(title.Kind), null, SecretField.Value, credential ? ShortcutName(Key.C) : null);
        if (otp) yield return new(Ui.Text("Код OTP"), null, SecretField.TotpKey);
        if (phrase)
            yield return new(Ui.Text("Парольная фраза"), null, SecretField.Passphrase);
        if (info.Service.Length > 0) yield return new(Ui.Text("Сервис / URL"), info.Service,
            Shortcut: credential ? ShortcutName(Key.U) : null);
        if (info.Purpose.Length > 0) yield return new(Ui.Text("Назначение"), info.Purpose);
        if (info.Scopes.Length > 0) yield return new(Ui.Text("Права доступа"), info.Scopes);
        if (info.Expires != null) yield return new(Ui.Text("Действует до"), info.Expires.Value.ToString("yyyy-MM-dd"));
        if (info.Note.Length > 0) yield return new(Ui.Text("Заметка"), info.Note);
        if (note)
            yield return new(Ui.Text("Защищённая заметка"), null, SecretField.PrivateNote);
    }

    private async Task CopyField(SecretTitle title, EntryField field, Guid? revision = null)
    {
        if (!manager.IsOpen || pendingSystemLock) return;
        if (field.Protected == SecretField.TotpKey)
        {
            await CopyText(manager.OtpCode(title.Id, revision, Totp.At(DateTimeOffset.UtcNow).Counter));
            return;
        }
        var value = field.Protected is SecretField key ? ReadField(title.Id, key, revision) : field.Text!;
        await CopyText(value, suggestBase64: true);
    }

    private string ReadField(Guid id, SecretField key, Guid? revision) => revision is Guid version
        ? manager.HistoricalValue(id, version, key) : manager.ReadValue(id, key);

    private async Task CopyText(string text, bool suggestBase64 = false)
    {
        var clipboard = Clipboard ?? throw new InvalidOperationException(Ui.Text("Системный буфер обмена недоступен."));
        await secureClipboard.Copy(clipboard, text);
        if (pendingSystemLock) return;
        if (suggestBase64 && Base64Text.LooksEncoded(text))
        {
            SetStatus(Ui.Text("Оригинал скопирован. Похоже на Base64."));
            copyDecoded.Content = Ui.Text("Копировать декодированный текст");
            copyDecoded.IsVisible = true;
        }
        else SetStatus(Ui.Text("Значение скопировано."));
    }

    private Button CloseCardButton(Func<Task> close)
    {
        var button = SecretIcon("M4 5.5L5.5 4L12 10.5L18.5 4L20 5.5L13.5 12L20 18.5L18.5 20L12 13.5L5.5 20L4 18.5L10.5 12Z",
            Ui.Text("Закрыть карточку"));
        button.Click += async (_, _) => await close();
        ToolTip.SetTip(button, ShortcutTip(Ui.Text("Закрыть карточку"), "Esc"));
        BindShortcut(button, Key.Escape, close, KeyModifiers.None);
        return button;
    }

    private void ShowSecret(StackPanel panel, SecretTitle title, Action<SecretTitle?> display, Action<SecretTitle> edit, Action<SecretKind, KeyDraft?, bool>? createLinked, Func<Task> close, bool fromAgent = false, Action<SecretTitle>? moved = null)
    {
        var info = manager.Details(title.Id);
        var heading = Label((info.Favorite ? "★  " : "") + KindName(title.Kind), 19);
        heading.VerticalAlignment = VerticalAlignment.Center;
        var history = SecretIcon(HistoryPath, Ui.Text("История изменений"));
        history.Click += async (_, _) => await RunAction(() => ShowHistory(panel, title, () => display(title), fromAgent));
        var tools = Row(history);
        if (!fromAgent)
        {
            var editButton = SecretIcon(EditPath, Ui.Text("Изменить"));
            ToolTip.SetTip(editButton, ShortcutTip(Ui.Text("Изменить"), Key.E));
            editButton.Click += async (_, _) => await RunAction(() => { edit(title); return Task.CompletedTask; });
            var delete = DeleteButton(title);
            AutomationProperties.SetName(delete, Ui.Text("Удалить запись"));
            var exportEntry = SecretIcon(ExportIcon, Ui.Text("Экспорт записи"));
            exportEntry.Click += async (_, _) => await RunAction(() => ExportDialog(title));
            if (title.Kind is SecretKind.Login or SecretKind.Token or SecretKind.Ssh or SecretKind.Age)
            {
                var copyId = SecretIcon(CopyPath, Ui.Text("Копировать ID записи"));
                copyId.Click += async (_, _) => await RunAction(() => CopyText(title.Id.ToString()));
                tools.Children.Add(copyId);
            }
            tools.Children.Add(exportEntry);
            tools.Children.Add(editButton);
            tools.Children.Add(delete);
        }
        tools.Children.Add(CloseCardButton(close));
        panel.Children.Add(Pair(heading, tools, "*,Auto"));
        SecretFields(panel, title, info, EntryFields(title), null);
        ProjectField(panel, title);
        var actions = Row();
        if (!fromAgent)
        {
            var links = manager.EntryLinks.Where(l => l.Includes(title.Id)).ToArray();
            if (links.Length > 0)
            {
                var catalog = manager.AllTitles.ToDictionary(t => t.Id);
                foreach (var group in links.GroupBy(l => !l.Directed ? "Связанные записи" :
                    l.First == title.Id ? "Родительские записи" : "Дочерние записи"))
                {
                    panel.Children.Add(Label(Ui.Text(group.Key), 17));
                    var items = new StackPanel { Spacing = 4 };
                    foreach (var link in group)
                    {
                        var target = catalog[link.Other(title.Id)];
                        var text = $"{target}  ·  {KindName(target.Kind)}";
                        var button = new HyperlinkButton
                        {
                            Content = Label(text, 14), Padding = new Thickness(0), MinHeight = 24,
                            HorizontalAlignment = HorizontalAlignment.Left,
                            Cursor = new Avalonia.Input.Cursor(Avalonia.Input.StandardCursorType.Hand)
                        };
                        AutomationProperties.SetName(button, text);
                        Paint(button, HyperlinkButton.ForegroundProperty, "AccentInk");
                        button.Click += async (_, _) => await RunNavigation(() =>
                        {
                            display(target);
                            return Task.CompletedTask;
                        });
                        items.Children.Add(button);
                    }
                    panel.Children.Add(items);
                }
            }
            actions.Children.Add(Action(Ui.Text("Связать"), () => ChooseLinks(title, createLinked!, () => RefreshSecretList(title)), "accent"));
        }
        if (manager.History(title.Id).FirstOrDefault() is { } last)
            actions.Children.Add(Action(Ui.Text("Откатить к предыдущей версии"), () => Restore(title, last, fromAgent), "danger"));
        if (moved != null && manager.Projects.Any(p => p.Entries.Contains(title.Id)))
        {
            var place = SecretIcon(FolderGlyph, Ui.Text("Размещение записи"));
            place.Click += async (_, _) => await RunAction(() => PlaceEntry(title, moved));
            actions.Children.Add(place);
        }
        if (actions.Children.Count > 0) panel.Children.Add(actions);
        if (!fromAgent && title.Kind is SecretKind.Login or SecretKind.Token)
            panel.Children.Add(ConvertCredentialButton(title, info));
        EntryDates(panel, info);
    }

    private Button ConvertCredentialButton(SecretTitle title, SecretDetails info)
    {
        bool toToken = title.Kind == SecretKind.Login;
        var caption = Ui.Text(toToken ? "Преобразовать в токен / API-ключ" : "Преобразовать в логин и пароль");
        var button = Action(caption, async () =>
        {
            var message = Ui.Text(toToken
                ? "Пароль станет значением токена. Остальные поля и связи сохранятся."
                : "Значение токена станет паролем. Если указан адрес сайта, запись может использоваться для автозаполнения в браузере.");
            if (!await ConfirmAction(caption, Label(message), "Преобразовать", "Отмена") || !manager.IsOpen) return;
            var converted = manager.ConvertCredential(title.Id, toToken ? SecretKind.Token : SecretKind.Login);
            RefreshSecretList(converted);
            SetStatus(Ui.Text("Тип записи изменён."));
        });
        if (toToken && !ProjectSecret.CanBecomeToken(info.Login, manager.HasValue(title.Id, SecretField.TotpKey),
                manager.HasValue(title.Id, SecretField.Value)))
        {
            button.IsEnabled = false;
            ToolTip.SetShowOnDisabled(button, true);
            ToolTip.SetTip(button, Ui.Text("Нужен пароль без логина и ключа OTP."));
        }
        return button;
    }

    private void ProjectField(StackPanel panel, SecretTitle title)
    {
        var index = new FolderIndex(manager.Folders);
        var locations = manager.Projects.Where(p => p.Entries.Contains(title.Id)).Select(p =>
            index.FolderFor(p.Id, title.Id) is Guid id ? p.Name + " › " + index.Path(id) : p.Name).ToArray();
        SecretDetail(panel, title, new(Ui.Text("Проекты"), locations.Length == 0 ? Ui.Text("Без проекта") : string.Join(", ", locations)), null);
    }

    private static void EntryDates(StackPanel panel, SecretDetails info)
    {
        var dates = new List<string>();
        if (info.Created is { } created) dates.Add($"{Ui.Text("Создано")}  {created.LocalDateTime:dd.MM.yyyy HH:mm}");
        if (info.Updated is { } updated) dates.Add($"{Ui.Text("Изменено")}  {updated.LocalDateTime:dd.MM.yyyy HH:mm}");
        if (dates.Count == 0) return;
        var line = Label(string.Join("    ·    ", dates), 13);
        line.Classes.Add("secondary");
        panel.Children.Add(line);
    }

    private void SecretFields(StackPanel panel, SecretTitle title, SecretDetails info, IEnumerable<EntryField> fields, Guid? revision)
    {
        void Detail(EntryField field) => SecretDetail(panel, title, field, revision);
        Detail(new(Ui.Text("Название"), title.Name));
        foreach (var field in fields) Detail(field);
        if (info.Tags.Length > 0)
            panel.Children.Add(Pair(Label(Ui.Text("Теги"), 14), TagBadges(SecretTags.Parse(info.Tags)), "136,*"));
    }

    private void SecretDetail(StackPanel panel, SecretTitle title, EntryField field, Guid? revision)
    {
        var caption = Label(field.Name, 14);
        caption.VerticalAlignment = VerticalAlignment.Center;
        var value = new TextBox { IsReadOnly = true, IsUndoEnabled = false, TextWrapping = TextWrapping.Wrap,
            MaxHeight = 130, Text = field.Protected.HasValue ? Mask : field.Text,
            VerticalContentAlignment = VerticalAlignment.Center };
        AutomationProperties.SetName(value, field.Name);
        var copy = SecretIcon(CopyPath, Ui.Text("Копировать") + " · " + field.Name);
        if (revision == null && field.Shortcut != null)
            ToolTip.SetTip(copy, ShortcutTip(AutomationProperties.GetName(copy), field.Shortcut));
        copy.Click += async (_, _) => await RunAction(() => CopyField(title, field, revision));
        var buttons = Row();
        buttons.Spacing = 2;
        buttons.HorizontalAlignment = HorizontalAlignment.Right;
        buttons.VerticalAlignment = VerticalAlignment.Center;
        if (field.Protected == SecretField.TotpKey)
            AddOtpTimer(value, buttons, title.Id, revision);
        else if (field.Protected is SecretField key)
        {
            bool revealed = false;
            var show = SecretIcon(EyePath, Ui.Text("Показать") + " · " + field.Name);
            show.Click += async (_, _) => await RunAction(() =>
            {
                if (!manager.IsOpen || pendingSystemLock) return Task.CompletedTask;
                value.Text = revealed ? Mask : ReadField(title.Id, key, revision);
                revealed = !revealed;
                show.Content = Glyph(revealed ? HiddenPath : EyePath);
                var hint = Ui.Text(revealed ? "Скрыть" : "Показать") + " · " + field.Name;
                AutomationProperties.SetName(show, hint);
                ToolTip.SetTip(show, hint);
                SetStatus("");
                return Task.CompletedTask;
            });
            buttons.Children.Add(show);
        }
        if (field.Protected.HasValue || field.Text != null) buttons.Children.Add(copy);
        if (revision == null && title.Kind is SecretKind.Ssh or SecretKind.Age &&
            (field.Protected == SecretField.Value || field.Name == Ui.Text("Публичный ключ")))
        {
            buttons.Children.Add(SaveKeyButton(title.Kind, field.Protected.HasValue, () => title.Name,
                () => manager.Details(title.Id).PublicKey, () => manager.ReadValue(title.Id),
                () => manager.ReadValue(title.Id, SecretField.Passphrase)));
            if (field.Text == null && !field.Protected.HasValue) value.Watermark = Ui.Text("Будет получен при сохранении");
        }
        foreach (var button in buttons.Children.OfType<Button>()) button.Width = button.Height = 30;
        buttons.Margin = new Thickness(0, 0, 3, 0);
        value.InnerRightContent = buttons;
        panel.Children.Add(Pair(caption, value, "136,*"));
    }
    private static Button DialogButton(string text, string? role = null)
    {
        var button = new Button { Content = text, Height = 38, HorizontalContentAlignment = HorizontalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Stretch };
        if (role != null) button.Classes.Add(role);
        return button;
    }

    private async Task ChooseLinks(SecretTitle item, Action<SecretKind, KeyDraft?, bool> create, System.Action refresh)
    {
        var dialog = PinWindow(Ui.Text("Связать"));
        dialog.Width = 560;
        var links = manager.EntryLinks.Where(l => l.Directed).ToArray();
        var children = links.Select(l => l.First).ToHashSet();
        var parents = links.Select(l => l.Second).ToHashSet();
        var related = manager.Related(item.Id).ToHashSet();
        var child = new RadioButton { Content = Ui.Text("Как дочернюю"), IsEnabled = !children.Contains(item.Id) };
        var parent = new RadioButton { Content = Ui.Text("Как родительскую"), IsEnabled = !parents.Contains(item.Id) };
        child.IsChecked = child.IsEnabled;
        parent.IsChecked = !child.IsEnabled;
        var search = new TextBox { Watermark = Ui.Text("Поиск по названию или проекту") };
        var options = manager.AllTitles.Where(t => t.Id != item.Id).Select(t => new CheckBox
        {
            Content = $"{t}  ·  {KindName(t.Kind)}", Tag = t.Id, IsChecked = related.Contains(t.Id)
        }).ToArray();
        var choices = new StackPanel { Spacing = 4 };
        foreach (var option in options) choices.Children.Add(option);
        var empty = Label(Ui.Text("Подходящих записей нет."));
        choices.Children.Add(empty);
        var save = DialogButton(Ui.Text("Связать"), "accent");
        var add = DialogButton(Ui.Text("Создать новую запись"));
        var cancel = DialogButton(Ui.Text("Отмена"));
        cancel.IsCancel = true;
        cancel.Click += (_, _) => dialog.Close(false);
        bool Dirty() => options.Any(o => (o.IsChecked == true) != related.Contains((Guid)o.Tag!));
        void Update()
        {
            foreach (var option in options)
            {
                var id = (Guid)option.Tag!;
                var incompatible = child.IsChecked == true ? parents.Contains(id) : children.Contains(id);
                option.IsVisible = (related.Contains(id) || !incompatible) &&
                    option.Content!.ToString()!.Contains(search.Text ?? "", StringComparison.OrdinalIgnoreCase);
            }
            empty.IsVisible = !options.Any(o => o.IsVisible);
            save.IsEnabled = Dirty();
            add.IsEnabled = !save.IsEnabled;
        }
        foreach (var option in options) option.IsCheckedChanged += (_, _) => Update();
        child.IsCheckedChanged += (_, _) =>
        {
            foreach (var option in options.Where(o => !related.Contains((Guid)o.Tag!))) option.IsChecked = false;
            Update();
        };
        search.TextChanged += (_, _) => Update();
        Update();
        Func<Task>? start = null;
        add.Flyout = NewSecretMenu((kind, draft) => create(kind, draft, child.IsChecked == true),
            action => { start = action; dialog.Close(true); });
        save.Click += (_, _) => dialog.Close(true);
        dialog.Content = new StackPanel { Margin = new Thickness(24), Spacing = 14, Children = {
            Label(item.ToString(), 19), Label(Ui.Text("Добавить запись")), Row(child, parent),
            Label(Ui.Text("Выбрать существующие")), search, new ScrollViewer { MaxHeight = 210, Content = choices },
            Pair(add, Pair(save, cancel), "1*,1.25*") } };
        pinDialog = dialog;
        SetStatus("");
        try { if (!await dialog.ShowDialog<bool>(this) || pendingSystemLock || !manager.IsOpen) return; }
        finally { pinDialog = null; }
        if (start != null) { await start(); return; }
        manager.SetLinks(item.Id, options.Where(o => o.IsChecked == true).Select(o => (Guid)o.Tag!), parent.IsChecked == true);
        refresh();
    }
}
