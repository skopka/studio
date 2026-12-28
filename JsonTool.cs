using Avalonia.Platform.Storage;
using System.Security.Cryptography;
using System.Text;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;

namespace Skopka.Studio;

internal sealed partial class StudioWindow
{
    private Action? maskConfigurationValues;
    internal Func<FilePickerSaveOptions, Task<string?>>? ConfigurationSavePicker { get; set; }
    private async Task<string?> PickConfigurationDestination(FilePickerSaveOptions options)
    {
        if (ConfigurationSavePicker != null) return await ConfigurationSavePicker(options);
        var file = await StorageProvider.SaveFilePickerAsync(options);
        return file == null ? null : file.TryGetLocalPath() ?? throw new IOException(Ui.Text("Выберите локальный файл."));
    }

    private Action<Guid>? refreshConfiguration;
    private System.Action? resetConfiguration;
    private Func<bool, Task>? saveConfiguration;
    private Func<Task<bool>>? finishConfigurationEdit;

    internal static void SaveRecovered(string file, string backup, byte[] bytes, byte[] original, byte[]? expected)
    {
        void CheckOriginal()
        {
            if (expected != null && !SHA256.HashData(File.ReadAllBytes(file)).SequenceEqual(expected))
                throw new IOException(Ui.Text("Файл изменился. Откройте его заново."));
        }
        CheckOriginal();
        AtomicFile.Write(backup, original, false);
        if (!File.ReadAllBytes(backup).AsSpan().SequenceEqual(original))
            throw new IOException(Ui.Text("Не удалось проверить резервную копию. Исходный файл сохранён."));
        AtomicFile.WriteConfiguration(file, bytes, expected != null, CheckOriginal);
    }

    private async Task ConfigurationTool()
    {
        ClearDocument();
        SelectSection(sopsNav);
        Page(Ui.Text("Конфигурация"));
        var tab = await EnsureTabs();
        RememberPage(tabId: tab.Id);
        if (tab.Protected && !manager.IsOpen) body.Children.Add(CreateTabBar(tab).Bar);
        if (!await OpenDraft(tab)) return;
        var host = body;
        body.Children.Clear();
        body.Margin = new Thickness(0);
        body.Spacing = 0;
        var (tabs, caption) = CreateTabBar(tab);
        RememberTabs();
        var jsonText = tab.Text;
        var input = new TextBox { IsInactiveSelectionHighlightEnabled = true, AcceptsReturn = true, AcceptsTab = true, IsUndoEnabled = false, Text = jsonText,
            VerticalContentAlignment = VerticalAlignment.Top, Watermark = Ui.Text("Вставьте JSON, JSON5, YAML, .env или INI"),
            FontFamily = new FontFamily("Consolas, DejaVu Sans Mono, monospace"), FontSize = 14, Padding = new Thickness(12) };
        input.Classes.Add("configurationSource");
        input.FocusAdorner = null;
        input.TextWrapping = wrapLines ? TextWrapping.Wrap : TextWrapping.NoWrap;
        ScrollViewer.SetHorizontalScrollBarVisibility(input, wrapLines ? ScrollBarVisibility.Disabled : ScrollBarVisibility.Auto);
        ScrollViewer.SetVerticalScrollBarVisibility(input, ScrollBarVisibility.Auto);
        AutomationProperties.SetName(input, "JSON");
        var path = new TextBox { Text = tab.Query };
        SearchAction(path, focusShortcut: true);
        AutomationProperties.SetName(path, Ui.Text("Поиск"));
        ToolTip.SetTip(path, ShortcutTip(Ui.Text("Поиск"), Key.F) + Environment.NewLine +
            ShortcutTip(Ui.Text("Поиск · следующее или предыдущее совпадение"), "Enter / Shift+Enter"));
        var byPath = new CheckBox { Content = Ui.Text("Поиск по пути"), IsChecked = tab.ByPath };
        ToolTip.SetTip(byPath, Ui.Text("Путь, например services.0.name или services[0].name"));
        AutomationProperties.SetName(byPath, Ui.Text("Поиск по пути"));
        var outline = new TreeView();
        outline.Classes.Add("configuration");
        AutomationProperties.SetName(outline, Ui.Text("Дерево ключей"));
        var hint = Label("", 13);
        hint.Classes.Add("secondary");
        hint.IsVisible = false;
        hint.PropertyChanged += (_, e) =>
        {
            if (e.Property == TextBlock.TextProperty) hint.IsVisible = !string.IsNullOrEmpty(hint.Text);
        };
        var error = new Button { IsVisible = false, Padding = new Thickness(8, 4), HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Left };
        error.Classes.Add("danger");
        var selection = new SelectableTextBlock { TextWrapping = TextWrapping.Wrap, MaxHeight = 90 };
        var treeFrame = new Border { CornerRadius = new CornerRadius(8), BorderThickness = new Thickness(1),
            Padding = new Thickness(8), Child = outline };
        Paint(treeFrame, Border.BackgroundProperty, "Surface");
        Paint(treeFrame, Border.BorderBrushProperty, "Line");
        var actions = new MenuFlyout();
        var tools = new Button { Content = Row(Label(Ui.Text("Действия с текстом"), 14),
            Glyph("M5 8L12 15L19 8L20.5 9.5L12 18L3.5 9.5Z")), Flyout = actions,
            HorizontalAlignment = HorizontalAlignment.Stretch, MinHeight = 36 };
        AutomationProperties.SetName(tools, Ui.Text("Действия с текстом"));
        actions.Opened += (_, _) => editorDropdownOpen = true;
        actions.Closed += (_, _) => { editorDropdownOpen = false; relayoutMenu?.Invoke(); };
        var copy = new Button { Content = Row(Glyph(CopyPath), Label(Ui.Text("Копировать"), 14)), IsEnabled = false,
            VerticalAlignment = VerticalAlignment.Center };
        AutomationProperties.SetName(copy, Ui.Text("Копировать JSON"));
        var treeMode = new CheckBox { Content = Ui.Text("Дерево"), IsChecked = tab.Tree };
        AutomationProperties.SetName(treeMode, Ui.Text("Дерево"));
        var showValues = new CheckBox { Content = Ui.Text("Показать все значения"), IsVisible = false };
        AutomationProperties.SetName(showValues, Ui.Text("Показать все значения"));
        ToolTip.SetTip(showValues, Ui.Text("Раскрыть значения в дереве и исходном тексте. Щёлкните по значению в тексте, чтобы скопировать или изменить его."));
        var sops = new CheckBox { Content = "SOPS", IsChecked = tab.Sops };
        var keys = new ComboBox { HorizontalAlignment = HorizontalAlignment.Stretch };
        AutomationProperties.SetName(keys, Ui.Text("Ключ age"));
        async Task UnlockConfiguration()
        {
            if (manager.IsOpen || pendingSystemLock) return;
            if (manager.ScreenLocked) await UnlockWithPin();
            else if (manager.Exists) await OpenContainer();
            else await CreateContainer(false);
        }
        var unlock = Action(Ui.Text(manager.Exists ? "Разблокировать" : "Создать контейнер"), UnlockConfiguration, manager.Exists ? "danger" : null);
        static Button Command(string name) => new() { Content = Ui.Text(name), MinHeight = 38 };
        var import = Command("Импорт ключа age…");
        var keyRow = new StackPanel { Spacing = 6, Children = { keys, import } };
        var keyOptions = new StackPanel { Children = { keyRow, unlock } };
        var syntaxPicker = new ComboBox { ItemsSource = Configuration.Formats.Prepend(Ui.Text("Авто")).ToArray(),
            SelectedIndex = Array.IndexOf(Configuration.Formats, tab.Syntax) + 1, MinWidth = 100 };
        AutomationProperties.SetName(syntaxPicker, Ui.Text("Формат текста"));
        var target = new ComboBox { ItemsSource = Configuration.Formats, SelectedIndex = 0, MinWidth = 95 };
        AutomationProperties.SetName(target, Ui.Text("Конвертация"));
        var convert = Command("Преобразовать");
        var filename = Label("", 14);
        ToolTip.SetTip(filename, tab.File);
        filename.TextTrimming = TextTrimming.CharacterEllipsis;
        filename.TextWrapping = TextWrapping.NoWrap;
        var openFile = Command("Открыть…");
        var attachment = Command("Прикрепить к проекту…");
        var ownerLabel = Label("", 13);
        ownerLabel.Classes.Add("secondary");
        var saveFile = Command("Сохранить");
        saveFile.Classes.Add("accent");
        var saveAs = Command("Сохранить как…");
        var breadcrumbs = new WrapPanel { VerticalAlignment = VerticalAlignment.Center };
        var rename = SecretIcon(EditPath, Ui.Text("Изменить имя"));
        var field = new TextBox { IsReadOnly = true, InnerRightContent = rename, MinHeight = 38,
            VerticalContentAlignment = VerticalAlignment.Center, IsUndoEnabled = false };
        AutomationProperties.SetName(field, Ui.Text("Имя поля"));
        var reveal = SecretIcon(EyePath, Ui.Text("Раскрыть"));
        var pencil = SecretIcon(EditPath, Ui.Text("Изменить значение"));
        var copyValue = SecretIcon(CopyPath, Ui.Text("Копировать значение"));
        const string expandPath = "M14 3H21V10H19V6.4L14 11.4L12.6 10L17.6 5H14Z M10 21H3V14H5V17.6L10 12.6L11.4 14L6.4 19H10Z";
        const string collapsePath = "M13 4H15V7.6L20 2.6L21.4 4L16.4 9H20V11H13Z M11 20H9V16.4L4 21.4L2.6 20L7.6 15H4V13H11Z";
        var expand = SecretIcon(expandPath, Ui.Text("Развернуть поле"));
        expand.Focusable = false;
        var types = new[] { Ui.Text("Строка"), Ui.Text("Число"), Ui.Text("Логическое значение"), "null" };
        var kind = SecretIcon("M5 8L12 15L19 8L20.5 9.5L12 18L3.5 9.5Z", Ui.Text("Тип поля"));
        var typeMenu = new MenuFlyout();
        kind.Flyout = typeMenu;
        var valueTools = Row(kind, reveal, copyValue, pencil, expand);
        valueTools.VerticalAlignment = VerticalAlignment.Top;
        const double compactHeight = 235;
        var value = new TextBox { AcceptsReturn = true, MinHeight = 38, MaxHeight = compactHeight, TextWrapping = TextWrapping.Wrap,
            InnerRightContent = valueTools, IsReadOnly = true,
            VerticalContentAlignment = VerticalAlignment.Center, IsUndoEnabled = false };
        AutomationProperties.SetName(value, Ui.Text("Значение JSON"));
        async void CopySelection(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
        {
            if (sender is not TextBox { PasswordChar: '\0', SelectedText: { Length: > 0 } text }) return;
            e.Handled = true;
            if (!pendingSystemLock && body == host)
                await RunAction(() => CopyText(text, suggestBase64: true));
        }
        value.CopyingToClipboard += CopySelection;
        const string openLock = "M5 10H15V7A3 3 0 0 0 9 7H7A5 5 0 0 1 17 7V10H19V22H5Z M11 14V18H13V14Z";
        var fieldLock = SecretIcon(LockIcon, "");
        var childLocks = new List<(Button Button, JsonItem Node)>();
        static Grid FieldRow(Control key, Control data, Control action)
        {
            var slot = new Border { Width = 34, VerticalAlignment = VerticalAlignment.Center, Child = action };
            return Pair(Pair(key, data, "1*,2*"), slot, "*,Auto");
        }
        var close = SecretIcon("M4 5.5L5.5 4L12 10.5L18.5 4L20 5.5L13.5 12L20 18.5L18.5 20L12 13.5L5.5 20L4 18.5L10.5 12Z", Ui.Text("Закрыть карточку"));
        var addNode = SecretIcon(AddNodePath, NodeLabel(NodeCommand.Add));
        var duplicate = SecretIcon(CopyPath, Ui.Text("Создать копию"));
        var removeNode = SecretIcon(TrashPath, NodeLabel(NodeCommand.Remove));
        var nodeTools = Row(addNode, duplicate, removeNode, close);
        nodeTools.Spacing = 2;
        var entries = new StackPanel { Spacing = 5 };
        var fieldError = ErrorLabel("", 14);
        fieldError.IsVisible = false;
        // Keep the same TextBox in the visual tree. Reparenting would trigger apply-on-blur.
        var editRow = new Grid
        {
            ColumnDefinitions = new("1*,2*,34"), ColumnSpacing = 12, RowDefinitions = new("Auto,Auto"),
            Children = { field, value, fieldLock }
        };
        Grid.SetColumn(value, 1);
        Grid.SetColumn(fieldLock, 2);
        fieldLock.VerticalAlignment = VerticalAlignment.Center;
        var editingBlock = new StackPanel { Spacing = 4, Children = { editRow, fieldError } };
        void AlignError()
        {
            double left = field.IsReadOnly ? value.TranslatePoint(default, editRow)?.X ?? 0 : 0;
            fieldError.Margin = new Thickness(Math.Max(0, left), 0, 0, 0);
        }
        editRow.SizeChanged += (_, _) => AlignError();
        var headerSlot = new Border { Child = editingBlock };
        var details = CardContent(Pair(breadcrumbs, nodeTools, "*,Auto"), headerSlot, selection, entries);
        details.Padding = new Thickness(16);
        const double inspectorWidth = 756;
        var inspector = new ScrollViewer { Content = details, IsVisible = false, MaxWidth = inspectorWidth,
            HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(8, 0, 0, 0) };
        bool expanded = false;
        void FitValue()
        {
            value.Height = expanded ? Math.Max(260, inspector.Bounds.Height - 185) : double.NaN;
        }
        void ExpandValue(bool enabled)
        {
            if (expanded == enabled) return;
            expanded = enabled;
            Grid.SetColumnSpan(field, enabled ? 2 : 1);
            Grid.SetRow(value, enabled ? 1 : 0);
            Grid.SetColumn(value, enabled ? 0 : 1);
            Grid.SetColumnSpan(value, enabled ? 3 : 1);
            editRow.RowSpacing = enabled ? 6 : 0;
            value.MaxHeight = enabled ? double.PositiveInfinity : compactHeight;
            value.VerticalContentAlignment = enabled ? VerticalAlignment.Top : VerticalAlignment.Center;
            FitValue();
            expand.Content = Glyph(enabled ? collapsePath : expandPath);
            var hint = Ui.Text(enabled ? "Свернуть поле" : "Развернуть поле");
            ToolTip.SetTip(expand, hint);
            AutomationProperties.SetName(expand, hint);
        }
        inspector.SizeChanged += (_, _) => { if (expanded) FitValue(); };
        expand.Click += (_, _) =>
        {
            if (value.IsReadOnly || busy || pendingSystemLock) return;
            ExpandValue(!expanded);
            value.Focus();
            Dispatcher.UIThread.Post(() =>
            {
                if (!value.IsReadOnly && editingBlock.IsEffectivelyVisible) editingBlock.BringIntoView();
            }, DispatcherPriority.Loaded);
        };
        var lines = new ConfigurationLines(input);
        var sourceView = Pair(lines, new Grid { Children = { input, lines.RangeLayer } }, "Auto,*");
        sourceView.ColumnSpacing = 0;
        var startObject = Command("Создать объект");
        var startArray = Command("Создать массив");
        var startFile = Command("Добавить узел");
        var emptyTree = Row(startObject, startArray, startFile);
        emptyTree.HorizontalAlignment = HorizontalAlignment.Center;
        emptyTree.VerticalAlignment = VerticalAlignment.Center;
        emptyTree.IsVisible = false;
        var editor = new Grid { Children = { sourceView, treeFrame, emptyTree } };
        var shade = new Border { Background = new SolidColorBrush(Color.FromArgb(95, 0, 0, 0)), IsVisible = false };
        var content = new Grid { Children = { editor, shade, inspector } };
        void ArrangeInspector()
        {
            double width = content.Bounds.Width;
            var narrow = width < 1020;
            inspector.Width = Math.Min(inspectorWidth, Math.Max(0, width - (narrow ? 8 : 408)));
            shade.IsVisible = inspector.IsVisible && narrow;
            editor.Margin = new Thickness(0, 0, inspector.IsVisible && !narrow ? inspector.Width + 8 : 0, 0);
        }
        content.SizeChanged += (_, _) => ArrangeInspector();
        hint.TextWrapping = TextWrapping.Wrap;
        foreach (var control in new Control[] { syntaxPicker, openFile, attachment, import, unlock,
            saveFile, saveAs, copy, target, convert }) control.HorizontalAlignment = HorizontalAlignment.Stretch;
        var openSearch = EditorGroup("Поиск", SearchGlyph, path, byPath, hint, error);
        BindShortcut(content, Key.F, () =>
        {
            if (!showEditorMenu)
            {
                showEditorMenu = true;
                RefreshEditorMenu();
            }
            if (sidebarCompact) openSearch();
            FocusSearch(path);
            return Task.CompletedTask;
        });
        EditorGroup("Файл и формат", "M2 5H10L12 7H22V19H2Z M4 9V17H20V9Z",
            filename, ownerLabel, syntaxPicker, openFile, attachment);
        EditorGroup("Режим просмотра", "M3 3H21V21H3Z M5 5V19H10V5Z M12 5V19H19V5Z", treeMode, showValues, sops, keyOptions, tools);
        EditorGroup("Документ", "M3 3H17L21 7V21H3Z M6 5V10H16V5Z M6 13V19H18V13Z", saveFile, saveAs, copy);
        EditorGroup("Конвертация", "M3 6H16V3L22 7L16 11V8H3Z M21 16H8V13L2 17L8 21V18H21Z", target, convert);
        foreach (var picker in new[] { syntaxPicker, keys, target })
        {
            picker.DropDownOpened += (_, _) => editorDropdownOpen = true;
            picker.DropDownClosed += (_, _) => { editorDropdownOpen = false; relayoutMenu?.Invoke(); };
        }
        var draft = new StackPanel { Spacing = 10 };
        var backdrop = new Border { Background = new SolidColorBrush(Color.FromArgb(110, 0, 0, 0)), IsVisible = false };
        var overlay = new ScrollViewer { Content = CardContent(draft), IsVisible = false, MaxWidth = 510,
            HorizontalAlignment = HorizontalAlignment.Right };
        var diagnostic = ErrorLabel("", 14);
        var syntaxError = new Button { Content = diagnostic, IsVisible = false, Margin = new Thickness(12, 4),
            HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Left };
        syntaxError.Classes.Add("danger");
        var workspace = new Grid { Children = { content, backdrop, overlay } };
        var page = new Grid { RowDefinitions = new RowDefinitions("Auto,*,Auto"), Children = { tabs, workspace, syntaxError } };
        Grid.SetRow(workspace, 1);
        Grid.SetRow(syntaxError, 2);
        body.Children.Add(page);
        work.VerticalScrollBarVisibility = ScrollBarVisibility.Disabled;
        void Resized(object? sender, SizeChangedEventArgs args) => page.Height = work.Bounds.Height;
        void UpdateStatus(object? sender, AvaloniaPropertyChangedEventArgs args)
        {
            if (args.Property == TextBlock.TextProperty) status.IsVisible = !string.IsNullOrEmpty(status.Text);
        }
        page.Height = work.Bounds.Height;
        status.IsVisible = !string.IsNullOrEmpty(status.Text);
        status.PropertyChanged += UpdateStatus;
        work.SizeChanged += Resized;
        Configuration? document = null;
        Configuration? beforeSourceEdit = null;
        bool replacing = false;
        JsonItem? root = null, selected = null;
        string originalValue = "";
        bool revealed = false;
        bool syncing = false, loading = false, settingText = false;
        var matches = new List<int>();
        int match = 0;

        int offset = 0;
        CancellationTokenSource? parsing = null;

        var views = new Dictionary<JsonItem, TreeViewItem>();
        var paths = new Dictionary<JsonItem, string>();
        bool updatingTree = false;
        string format = "";
        NodeType originalType = NodeType.String;
        NodeType editType = NodeType.String;
        JsonItem? inlineChild = null;
        bool refreshingKeys = false;
        var secretRows = new Dictionary<JsonItem, (TextBlock Title, string Prefix)>();
        Dictionary<JsonItem, string>? previewValues = null;
        SourceValueEdit? sourceEdit = null;
        int previewRevision = 0;
        void UpdateSourceAccess()
        {
            input.IsReadOnly = Changed() || previewValues != null && (sourceEdit == null || tab.Tree ||
                Math.Min(input.SelectionStart, input.SelectionEnd) < sourceEdit.Start ||
                Math.Max(input.SelectionStart, input.SelectionEnd) > sourceEdit.End(input.Text?.Length ?? 0));
        }
        input.PropertyChanged += (_, e) =>
        {
            if (sourceEdit != null && (e.Property == TextBox.SelectionStartProperty || e.Property == TextBox.SelectionEndProperty))
                UpdateSourceAccess();
        };
        void SetPreview(Dictionary<JsonItem, string>? values)
        {
            FlyoutBase.GetAttachedFlyout(input)?.Hide();
            FlyoutBase.SetAttachedFlyout(input, null);
            sourceEdit = null;
            input.SetValue(SourcePresenter.PreviewsProperty, values == null ? null : document!.SourcePreviews(values));
            previewValues = values;
            UpdateSourceAccess();
            foreach (var (node, row) in secretRows)
                row.Title.Text = row.Prefix + (values?.GetValueOrDefault(node) ?? document!.Display(node));
        }
        void MaskValues()
        {
            // Ignore late SOPS responses after focus has left the window.
            previewRevision++;
            showValues.IsChecked = false;
        }
        maskConfigurationValues = MaskValues;
        void OnDeactivate(object? sender, EventArgs e) => MaskValues();
        Deactivated += OnDeactivate;
        showValues.IsCheckedChanged += async (_, _) =>
        {
            if (showValues.IsChecked != true) { SetPreview(null); return; }
            if (previewValues != null) return;
            await RunAction(async () =>
            {
                if (document is not { Sealed: true } config || !await EnsureKey()) return;
                var key = CurrentKey();
                var revision = previewRevision;
                try
                {
                    var values = await manager.ReadPreviewValues(config, key);
                    if (revision != previewRevision || pendingSystemLock || !manager.IsOpen || body != host || document != config ||
                        input.Text != config.Text || !IsVisible || !IsActive || tab.KeyId != key) return;
                    SetPreview(values);
                    SetStatus("");
                }
                catch (Exception ex) when (ex is InvalidOperationException or InvalidDataException or JsonIssue or System.Text.Json.JsonException)
                {
                    SetStatus(Ui.Text("Не удалось расшифровать значения. Проверьте ключ и целостность файла."), error: true);
                }
            });
            showValues.IsChecked = previewValues != null;
        };
        JsonItem? ActiveField() => inlineChild ?? selected;
        bool Editing() => !field.IsReadOnly || !value.IsReadOnly;
        bool Changed() => selected != null && (!field.IsReadOnly && field.Text != ActiveField()?.Name ||
            !value.IsReadOnly && ((value.Text ?? "") != originalValue || editType != originalType));
        hasChanges = Changed;
        void RememberKey(Guid key)
        {
            if (key == Guid.Empty || tab.File == null || manager.Attachment(tab.File) is not { } link) return;
            manager.ConfigureFile(tab.File, link.Project, link.Syntax ?? document?.Format, key);
        }
        void Refresh(Guid id)
        {
            if (previewValues != null) MaskValues();
            var owner = tab.File == null ? null : manager.FileOwner(tab.File);
            var outside = owner != null && manager.CurrentProject is { } scope && scope.Id != owner.Id;
            import.IsEnabled = !outside;
            var options = manager.ConfigurationKeys(owner?.Id);
            var desired = id != Guid.Empty ? id : owner != null ? manager.ConfigurationKey(tab.File!) : tab.KeyId;
            refreshingKeys = true;
            try
            {
                keys.ItemsSource = options;
                keys.SelectedItem = options.FirstOrDefault(k => k.Id == desired);
                tab.KeyId = (keys.SelectedItem as SecretTitle)?.Id ?? Guid.Empty;
                keys.PlaceholderText = Ui.Text(outside ? "Переключитесь на проект файла." : options.Length == 0 ? "Нет ключей age в этом проекте" : "Выберите ключ age");
            }
            finally { refreshingKeys = false; }
            attachment.Content = Ui.Text(owner == null ? "Прикрепить к проекту…" : "Настройки файла…");
            ownerLabel.Text = owner?.Name ?? "";
            ownerLabel.IsVisible = owner != null;
            if (id != Guid.Empty)
            {
                if (tab.KeyId != Guid.Empty)
                {
                    RememberKey(id);
                    if (selected != null && !Editing()) Inspect(selected);
                }
                else SetStatus(Ui.Text("Ключ должен принадлежать этому проекту."), error: true);
            }
            RefreshView();
        }
        refreshConfiguration = Refresh;
        void CapturePosition()
        {
            tab.Caret = input.CaretIndex;
            tab.Node = selected != null && document != null ? document.Paths.GetValueOrDefault(selected) : null;
        }
        captureDraft = () =>
        {
            if (tab.Protected) return;
            CapturePosition();
            tab.Rename = !field.IsReadOnly;
            var editor = tab.Rename ? field : value;
            tab.Edit = Changed() ? editor.Text ?? "" : null;
            tab.EditCaret = editor.CaretIndex;
            if (tab.Edit != null && inlineChild != null && document != null) tab.Node = document.Paths[inlineChild];
            tab.EditType = value.IsReadOnly ? null : editType;
            tab.ReplacingSecret = replacing && tab.Edit != null;
        };
        resetConfiguration = () =>
        {
            Deactivated -= OnDeactivate;
            maskConfigurationValues = null;
            MaskValues();
            secretRows.Clear();
            work.SizeChanged -= Resized;
            status.PropertyChanged -= UpdateStatus;
            status.IsVisible = true;
            work.VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
            captureDraft = null;
            if (!tab.Protected) CapturePosition();
            parsing?.Cancel();
            document = beforeSourceEdit = null;
            entries.Children.Clear();
            outline.Items.Clear();
            value.Text = "";
            draft.Children.Clear();
            restoreNode = null;
            saveConfiguration = null;
            finishConfigurationEdit = null;
            refreshConfiguration = null;
            if (!manager.IsOpen) tab.KeyId = Guid.Empty;
        };
        async Task ImportKey()
        {
            if (!await FinishEdit()) return;
            var key = await ImportPrivateKey(SecretKind.Age);
            if (key == null || !manager.IsOpen || pendingSystemLock) return;
            tabs.IsEnabled = editorCommands.IsEnabled = content.IsEnabled = false;
            overlay.IsVisible = backdrop.IsVisible = true;
            void Cancel()
            {
                overlay.IsVisible = backdrop.IsVisible = false;
                draft.Children.Clear();
                tabs.IsEnabled = editorCommands.IsEnabled = content.IsEnabled = true;
                returnToCard = null;
                hasChanges = Changed;
            }
            returnToCard = Cancel;
            var projectName = tab.File == null ? null : manager.FileOwner(tab.File)?.Name;
            EditSecret(draft, projectName ?? manager.NewEntryProject, null, null, SecretKind.Age, key, Cancel, null,
                () => RunNavigation(() => { Cancel(); return Task.CompletedTask; }),
                saved =>
                {
                    Cancel();
                    RefreshProjects();
                    SetStatus(Ui.Text("Запись сохранена."));
                    Refresh(saved.Id);
                });

        }

        Guid CurrentKey() => keys.SelectedItem is SecretTitle key ? key.Id :
            throw new InvalidOperationException(Ui.Text("Выберите ключ age"));
        async Task<bool> EnsureKey(JsonItem? item = null)
        {
            if (document?.Sealed != true) return true;
            var config = document;
            await UnlockConfiguration();
            if (pendingSystemLock || !manager.IsOpen || body != host || document != config) return false;
            if (!tab.Sops) { tab.Sops = true; sops.IsChecked = true; RefreshView(); }
            if (keys.SelectedItem is SecretTitle) return true;
            var message = Ui.Text("Не выбран ключ расшифровки. Выберите ключ age в меню SOPS.");
            if (item != null && selected != null && config.Paths.ContainsKey(item))
            {
                if (ActiveField() != item) Inspect(selected, item);
                ShowFieldError(message);
                Dispatcher.UIThread.Post(() => fieldError.BringIntoView(), DispatcherPriority.Loaded);
            }
            else SetStatus(message, error: true);
            return false;
        }
        void RefreshView()
        {
            caption();
            var sealedFile = document?.Sealed == true;
            bool editingFile = tab.File != null;
            syntaxPicker.IsVisible = !editingFile;
            syntaxPicker.IsEnabled = !sealedFile && !Changed();
            filename.IsVisible = editingFile;
            filename.Text = tab.File == null ? "" : manager.FileLabel(tab.File);
            saveAs.IsVisible = editingFile;
            convert.IsEnabled = document != null && (!sealedFile || tab.Sops) && !Changed() && target.SelectedItem is string destination && destination != document.Format;
            attachment.IsVisible = editingFile;
            attachment.IsEnabled = !Changed() && !tab.RulesChanged;
            path.IsEnabled = byPath.IsEnabled = treeMode.IsEnabled = !Changed();
            keys.IsEnabled = !Changed() || sealedFile && keys.SelectedItem == null;
            sops.IsEnabled = (!sealedFile || !tab.Sops) && !Changed();
            UpdateSourceAccess();
            treeFrame.IsVisible = tab.Tree;
            showValues.IsVisible = sealedFile || sourceEdit != null;
            emptyTree.IsVisible = tab.Tree && string.IsNullOrWhiteSpace(input.Text);
            startFile.IsVisible = CurrentSyntax() is ".env" or "INI";
            startObject.IsVisible = !startFile.IsVisible;
            startArray.IsVisible = !startFile.IsVisible && !tab.Sops;
            inspector.IsVisible = selected != null;
            ArrangeInspector();
            sourceView.IsVisible = !tab.Tree;
            keyOptions.IsVisible = tab.Sops;
            keyRow.IsVisible = manager.IsOpen;
            unlock.IsVisible = !manager.IsOpen;
            tools.IsVisible = !tab.Tree;
            tools.IsEnabled = document != null && !Changed();
            foreach (var item in actions.Items.OfType<MenuItem>())
                item.IsVisible = document?.Supports((SourceAction)item.Tag!) == true;
            saveAs.IsEnabled = saveFile.IsEnabled = copy.IsEnabled = document != null;
            bool canEdit = !sealedFile || tab.Sops && keys.SelectedItem != null;
            rename.IsVisible = field.IsReadOnly && selected != null && document?.Parent(ActiveField()!)?.Shape == '{';
            rename.IsEnabled = value.IsReadOnly;
            pencil.IsEnabled = field.IsReadOnly && value.IsReadOnly;
            expand.IsVisible = !value.IsReadOnly;
            var editHint = ShortcutTip(Ui.Text("Правка поля · применить или отменить"), "Enter / Esc");
            if (inlineChild != null)
                editHint += Environment.NewLine + ShortcutTip(Ui.Text("В группе · следующее или предыдущее поле"), "Tab / Shift+Tab");
            ToolTip.SetTip(field, field.IsReadOnly ? null : editHint);
            ToolTip.SetTip(value, value.IsReadOnly ? null : editHint);
            if (value.IsReadOnly) ExpandValue(false);
            kind.IsVisible = !value.IsReadOnly && document?.Flat == false;
            pencil.IsVisible = ActiveField()?.Shape == 0 && value.IsReadOnly;
            copyValue.IsVisible = pencil.IsVisible && field.IsReadOnly;
            addNode.IsVisible = selected != null && (selected.Shape != 0 || selected != root);
            duplicate.IsVisible = removeNode.IsVisible = selected != null && selected != root;
            addNode.IsEnabled = duplicate.IsEnabled = removeNode.IsEnabled = canEdit && !Changed();
            close.IsVisible = selected != null;
            fieldLock.IsVisible = ActiveField()?.Shape == 0 && tab.Sops;
            fieldLock.IsEnabled = canEdit && !Editing();
            foreach (var (button, _) in childLocks) button.IsEnabled = fieldLock.IsEnabled;

            reveal.IsVisible = ActiveField() is { } active && Masked(active);
            reveal.IsEnabled = field.IsReadOnly;
            reveal.Content = Glyph(revealed ? HiddenPath : EyePath);
            ToolTip.SetTip(reveal, Ui.Text(revealed ? "Скрыть" : "Раскрыть"));
        }
        void ResetNode()
        {
            inlineChild = null;
            selected = null;
            lines.ClearRange();
            fieldError.IsVisible = false;
            childLocks.Clear();
            entries.Children.Clear();
            breadcrumbs.Children.Clear();
            selection.Text = "";
            selection.IsVisible = false;
            value.Text = originalValue = "";
            field.IsReadOnly = value.IsReadOnly = true;
            field.Text = "";
            revealed = false;
            RefreshView();
        }
        void ValidateValue()
        {
            // The queued TextChanged from rendering a mask must not clear a decryption error.
            if (value.IsReadOnly || document == null || ActiveField() is not { } item) return;
            fieldError.IsVisible = false;
            try { document.EncodeField(item, value.Text ?? "", editType); }
            catch (InvalidDataException ex)
            {
                fieldError.Text = ex.Message;
                AlignError();
                fieldError.IsVisible = true;
            }
        }
        void SelectType(NodeType type)
        {
            editType = type;
            ToolTip.SetTip(kind, Ui.Text("Тип поля") + " · " + types[(int)type]);
            value.Watermark = types[(int)type];
            foreach (var option in typeMenu.Items.OfType<MenuItem>())
                option.Icon = Equals(option.Tag, type) ? Glyph("M3 12L9 18L21 6L19.5 4.5L9 15L4.5 10.5Z") : null;
        }
        typeMenu.Closed += (_, _) =>
        {
            if (!value.IsReadOnly && !busy) value.Focus();
        };
        foreach (var type in new[] { NodeType.String, NodeType.Number, NodeType.Boolean, NodeType.Null })
        {
            var option = new MenuItem { Header = types[(int)type], Tag = type };
            option.Click += (_, _) =>
            {
                if (value.IsReadOnly) return;
                SelectType(type);
                if (type == NodeType.Null) value.Text = "null";
                ValidateValue();
                RefreshView();
            };
            typeMenu.Items.Add(option);
        }
        value.TextChanged += (_, _) => { ValidateValue(); RefreshView(); };
        field.TextChanged += (_, _) => { if (!field.IsReadOnly) fieldError.IsVisible = false; RefreshView(); };
        treeMode.IsCheckedChanged += (_, _) =>
        {
            tab.Tree = treeMode.IsChecked == true;
            FlyoutBase.GetAttachedFlyout(input)?.Hide();
            if (tab.Tree && sourceEdit != null && document?.Text == input.Text) SetPreview(previewValues);
            RefreshView();
            if (tab.Tree && selected != null && views.TryGetValue(selected, out var item))
                Dispatcher.UIThread.Post(() => item.BringIntoView(), DispatcherPriority.Loaded);
            if (!loading && selected == null && root != null && !string.IsNullOrEmpty(path.Text)) Search();
        };
        void DisplaySops(bool enabled)
        {
            tab.Sops = enabled;
            sops.IsChecked = enabled;
            if (!enabled) { tab.OpenPaths.Clear(); tab.RulesChanged = false; }
            if (selected != null) Inspect(selected);
            RefreshView();
        }
        sops.IsCheckedChanged += async (_, _) =>
        {
            var enabled = sops.IsChecked == true;
            if (enabled == tab.Sops) return;
            await RunAction(async () =>
            {
                if (enabled)
                {
                    await UnlockConfiguration();
                    if (!manager.IsOpen || pendingSystemLock) return;
                }
                if (tab.File != null) manager.SetSopsMode(tab.File, enabled);
                DisplaySops(enabled);
                SetStatus("");
            });
            sops.IsChecked = tab.Sops;
        };
        keys.SelectionChanged += (_, _) =>
        {
            if (refreshingKeys) return;
            MaskValues();
            var chosen = (keys.SelectedItem as SecretTitle)?.Id ?? Guid.Empty;
            try { RememberKey(chosen); }
            catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException or System.Security.Cryptography.CryptographicException)
            {
                Refresh(Guid.Empty);
                SetStatus(Ui.Text("Не удалось сохранить настройки файла."), error: true);
                return;
            }
            tab.KeyId = chosen;
            if (selected != null && !Changed()) Inspect(selected);
            RefreshView();
        };

        async Task SetUntitled(string text, string? syntax, bool protect)
        {
            loading = true;
            try
            {
                tab.File = null;
                RememberTabs();
                tab.Baseline = "";
                tab.Fingerprint = [];
                filename.Text = "";
                ToolTip.SetTip(filename, null);
                tab.Syntax = syntax;
                syntaxPicker.SelectedIndex = Array.IndexOf(Configuration.Formats, tab.Syntax) + 1;
                path.Text = "";
                DisplaySops(protect);
                tab.OpenPaths.Clear();
                tab.RulesChanged = false;
                treeMode.IsChecked = false;
                SetText(text);
                await Parse();
                RefreshView();
            }
            finally { loading = false; }
            input.Focus();
            SetStatus("");
        }

        async Task ChooseFile()
        {
            CloseEditorDrawer();
            var choice = await ConfigurationFileDialog(false);
            if (pendingSystemLock || choice == null) return;
            if (choice.Source == FileSource.Project) choice = await ConfigurationFileDialog(true);
            while (!pendingSystemLock && choice is { Source: FileSource.Settings, Path: { } pathToEdit })
            {
                await ChangeFileSettings(pathToEdit);
                if (pendingSystemLock) return;
                choice = await ConfigurationFileDialog(true, choice.Query);
            }
            if (pendingSystemLock || choice == null) return;
            var file = choice.Source == FileSource.Disk
                ? await Pick(Ui.Text("Открыть файл…"), ["*.json", "*.json5", "*.yaml", "*.yml", "*.env", ".env", ".env.*", "*.ini"])
                : choice.Path;
            if (file != null && !pendingSystemLock) await Load(file);
            else SetStatus("");
        }

        async Task ConvertDocument()
        {
            var config = document;
            if (config == null || input.Text != config.Text || target.SelectedItem is not string destination || Changed()) return;
            if (tab.Sops && destination == "JSON5") throw new InvalidOperationException(Ui.Text("SOPS не поддерживает JSON5."));
            if (tab.File != null && configurationTabs.Count >= TabLimit)
                throw new InvalidOperationException(Ui.Text("Открыто 10 вкладок. Закройте одну из них."));
            var warning = Ui.Text(tab.File == null ? "Результат заменит текст вкладки." : "Результат откроется в новой вкладке.")
                + " " + Ui.Text("Комментарии и форматирование не сохранятся.");
            if (destination is ".env" or "INI")
                warning += "\n\n" + Ui.Text("Значения станут строками. В .env части пути разделяются двойным подчёркиванием, в INI используются секции и точки.");
            if (tab.Sops) warning += "\n\n" + Ui.Text("Все поля результата будут зашифрованы. Исключения не переносятся.");
            if (!await ConfirmDiscard(null, warning + "\n\n" + Ui.Text("Продолжить?"), config.Format + " → " + destination)) { SetStatus(""); return; }
            var result = await manager.ConvertConfiguration(config, destination, tab.Sops ? CurrentKey() : Guid.Empty);
            if (pendingSystemLock) return;
            var checkedResult = new Configuration(result, syntax: destination);
            if (tab.Sops != checkedResult.Sealed) throw Configuration.Ambiguous();
            if (tab.File == null) await SetUntitled(result, destination, tab.Sops);
            else
            {
                var converted = new ConfigurationTab { Text = result, Syntax = destination, Sops = tab.Sops, KeyId = tab.KeyId };
                configurationTabs.Add(converted);
                await ActivateTab(converted);
            }
            SetStatus("");
        }

        async Task Load(string file)
        {
            if (!await FinishEdit()) return;
            var existing = configurationTabs.FirstOrDefault(t => FileComparison.Equals(t.File, file));
            if (existing != null)
            {
                if (existing.Sops && manager.Attachment(file) != null) await UnlockConfiguration();
                if (pendingSystemLock) return;
                manager.RememberConfiguration(file);
                if (existing != tab) await ActivateTab(existing);
                else SetStatus("");
                return;
            }
            if (!tab.Empty)
            {
                if (configurationTabs.Count >= TabLimit) { SetStatus(Ui.Text("Открыто 10 вкладок. Закройте одну из них.")); return; }
                var next = new ConfigurationTab();
                await ReadConfigurationFile(next, file);
                if (pendingSystemLock) return;
                manager.RememberConfiguration(file);
                configurationTabs.Add(next);
                await ActivateTab(next);
                return;
            }
            await ReadConfigurationFile(tab, file);
            if (pendingSystemLock) return;
            tab.FirstOpen = false;
            if (tab.RequestUnlock)
            {
                tab.RequestUnlock = false;
                await UnlockConfiguration();
                if (pendingSystemLock) return;
            }
            RememberTabs();
            filename.Text = Path.GetFileName(file);
            ToolTip.SetTip(filename, file);
            tab.KeyId = Guid.Empty;
            Refresh(Guid.Empty);
            path.Text = "";
            tab.OpenPaths.Clear();
            tab.RulesChanged = false;
            DisplaySops(tab.Sops);
            loading = true;
            SetText(tab.Text);
            await Parse();
            loading = false;
            manager.RememberConfiguration(file);
            SetStatus("");
            RefreshView();
        }
        void SetText(string text)
        {
            if (sourceEdit != null) MaskValues();
            tab.Text = text;
            input.Text = text;
            beforeSourceEdit = null;
            input.CaretIndex = 0;
        }
        bool BaselineSealed()
        {
            try { return new Configuration(tab.Baseline, syntax: CurrentSyntax()).Sealed; }
            catch (JsonIssue) { return false; }
        }
        async Task<string?> Output()
        {
            if (document == null || input.Text != document.Text || Changed())
                throw new InvalidOperationException(Ui.Text("Завершите редактирование поля."));
            if (!document.Sealed && (beforeSourceEdit != null || tab.Baseline.Contains("sops", StringComparison.Ordinal) &&
                tab.Baseline != document.Text && BaselineSealed()))
                throw new InvalidDataException(Ui.Text("Повреждены метаданные SOPS. Восстановите их перед сохранением."));
            if (document.Sealed && !tab.RulesChanged)
            {
                if (!OriginalCiphertext(document))
                {
                    if (!await EnsureKey()) return null;
                    await manager.ReadConfiguration(document, CurrentKey());
                }
                return document.Text;
            }
            if (!tab.Sops) return document.Text;
            if (document.Sealed && !await ConfirmDiscard(null, Ui.Text("SOPS заменит правила шифрования для всего файла. Продолжить?"), Ui.Text("Шифровать")))
                throw new InvalidOperationException(Ui.Text("Отмена"));
            var output = await manager.ProtectConfiguration(document, CurrentKey(), new(tab.OpenPaths));
            if (pendingSystemLock) throw new OperationCanceledException();
            return output;
        }
        async Task Save(bool choose)
        {
            if (!await FinishEdit()) return;
            // Ctrl+S can arrive before the debounced parser has processed the final keystroke.
            if (parsing != null || input.Text != jsonText) await Parse();
            if (pendingSystemLock || document == null) { SetStatus(""); return; }
            var text = await Output();
            if (pendingSystemLock || text == null) return;
            var file = tab.File;
            bool overwrite = !choose && file != null;
            if (!overwrite)
            {
                var ext = document!.Extension;
                var result = await PickConfigurationDestination(new FilePickerSaveOptions {
                    Title = Ui.Text("Сохранить как…"), DefaultExtension = ext,
                    SuggestedFileName = "config." + (tab.Sops ? "sops." : "") + ext,
                    FileTypeChoices = [new FilePickerFileType(document.Format) { Patterns = ext == "yaml" ? ["*.yaml","*.yml"] : ["*." + ext] }]
                });
                if (result == null || pendingSystemLock) { SetStatus(""); return; }
                file = result;
                if (File.Exists(file)) throw new IOException(Ui.Text("Файл уже существует. Выберите новое имя."));
            }
            if (overwrite && !SHA256.HashData(File.ReadAllBytes(file!)).SequenceEqual(tab.Fingerprint))
                throw new IOException(Ui.Text("Файл изменился на диске. Ваши правки остались во вкладке. Используйте «Сохранить как…»."));
            if (pendingSystemLock) return;
            var bytes = Encoding.UTF8.GetBytes(text);
            string? backup = null;
            if (tab.RecoveryOriginal != null)
            {
                var original = overwrite ? File.ReadAllBytes(file!) : Encoding.UTF8.GetBytes(tab.RecoveryOriginal);
                if (overwrite && !SHA256.HashData(original).SequenceEqual(tab.Fingerprint))
                    throw new IOException(Ui.Text("Файл изменился. Откройте его заново."));
                backup = $"{file}.{DateTime.UtcNow:yyyyMMdd-HHmmss}-{Guid.NewGuid():N}.bak";
                SaveRecovered(file!, backup, bytes, original, overwrite ? tab.Fingerprint : null);
                tab.RecoveryOriginal = null;
            }
            else AtomicFile.WriteConfiguration(file!, bytes, overwrite, overwrite ? () =>
            {
                if (!SHA256.HashData(File.ReadAllBytes(file!)).SequenceEqual(tab.Fingerprint))
                    throw new IOException(Ui.Text("Файл изменился. Откройте его заново."));
            } : null);
            tab.File = file;
            RemoveDraft(tab);
            RememberTabs();
            filename.Text = Path.GetFileName(file);
            ToolTip.SetTip(filename, file);
            tab.Fingerprint = SHA256.HashData(bytes);
            tab.FormattedCiphertext = null;
            tab.Baseline = text;
            beforeSourceEdit = null;
            tab.RulesChanged = false;
            tab.Text = text;
            caption();
            if (input.Text != text) SetText(text);
            await Parse();
            if (sourceEdit != null && document?.Text == text) SetPreview(previewValues);
            if (!overwrite) { manager.RememberConfiguration(file!); Refresh(Guid.Empty); }
            SetStatus(backup == null ? Ui.Text("Файл сохранён.") :
                string.Format(Ui.Text("Файл восстановлен. Резервная копия: {0}"), backup));
        }
        copy.Click += async (_, _) => await RunAction(async () =>
        {
            if (!await FinishEdit()) return;
            if (Clipboard == null) throw new InvalidOperationException(Ui.Text("Системный буфер обмена недоступен."));
            var output = await Output();
            if (output == null) return;
            if (!pendingSystemLock) await secureClipboard.Copy(Clipboard, output);
            SetStatus(Ui.Text("Значение скопировано."));
        });
        bool Masked(JsonItem node) => document?.Encrypted(node) == true;
        void ShowFieldError(string message)
        {
            fieldError.Text = message;
            AlignError();
            fieldError.IsVisible = true;
            SetStatus("");
        }
        async Task<bool> ReadSecret(JsonItem item, Action<string> display)
        {
            var config = document;
            if (config == null || !await EnsureKey(item)) return false;
            try
            {
                var raw = await manager.ReadConfiguration(config, CurrentKey(), item);
                if (pendingSystemLock || !manager.IsOpen || document != config || body != host) return false;
                display(config.EditorValue(item, raw));
                fieldError.IsVisible = false;
                SetStatus("");
                return true;
            }
            catch (Exception ex) when (ex is InvalidOperationException or InvalidDataException or System.Text.Json.JsonException)
            {
                if (document == config && selected != null && !pendingSystemLock && manager.IsOpen && body == host)
                {
                    if (ActiveField() != item) Inspect(selected, item);
                    ShowFieldError(Ui.Text("Не удалось расшифровать значение. Проверьте ключ и целостность файла. Для замены нажмите карандаш."));
                }
                return false;
            }
        }
        async Task CopyValue(JsonItem? item)
        {
            if (item == null || item.Shape != 0 || document is not { } config || !config.Paths.ContainsKey(item) ||
                Changed() || pendingSystemLock || body != host || input.Text != config.Text) return;
            string? text = null;
            if (Masked(item))
            {
                if (!await ReadSecret(item, plain => text = plain)) return;
            }
            else text = config.EditorValue(item);
            if (text != null && !pendingSystemLock && document == config && body == host)
                await CopyText(text, suggestBase64: true);
        }
        async Task Reveal()
        {
            var current = ActiveField()!;
            if (!value.IsReadOnly)
            {
                revealed = !revealed;
                value.PasswordChar = revealed ? '\0' : '●';
                RefreshView();
                return;
            }
            if (revealed) { Inspect(selected!); return; }
            await ReadSecret(current, text =>
            {
                value.Text = originalValue = text;
                revealed = true;
                RefreshView();
            });
        }
        async Task Restructure(JsonItem item, string? name, JsonItem? target = null, DropAt side = DropAt.Inside, NodeEdit? action = null)
        {
            var doc = document!;
            if (doc.Sealed && !await ConfirmDiscard(message: Ui.Text("SOPS заново зашифрует документ с текущим ключом. Продолжить?"),
                title: "SOPS")) return;
            try
            {
                var change = await manager.ChangeConfigurationNode(doc, doc.Sealed ? CurrentKey() : Guid.Empty,
                    item, name, target, side, tab.OpenPaths, action);
                if (pendingSystemLock || document != doc) return;
                var dirty = tab.RulesChanged;
                SetText(change.Text);
                await Parse();
                tab.OpenPaths = change.Open;
                tab.RulesChanged = dirty;
                if (root?.Route(change.Path) is { } chain) ShowRoute(chain);
                SetStatus(Ui.Text("Изменения применены. Сохраните файл или скопируйте результат."));
            }
            catch (JsonIssue issue) { throw new InvalidDataException(issue.Message); }
        }
        bool CanAct(JsonItem node) => !busy && !Changed() && document != null && document.Paths.ContainsKey(node)
            && (!document.Sealed || tab.Sops && keys.SelectedItem != null);
        async Task RunNodeCommand(JsonItem? node, NodeCommand command)
        {
            if (node == null || !CanAct(node)) return;
            var doc = document!;
            await RunAction(async () =>
            {
                var operation = await NodeDialog(doc, node, command);
                if (operation != null && !pendingSystemLock && document == doc)
                    await Restructure(node, null, action: operation);
            });
        }
        MenuFlyout NodeMenu(JsonItem? node)
        {
            var menu = new MenuFlyout();
            void Option(NodeCommand command, string icon)
            {
                var option = new MenuItem { Header = NodeLabel(command), Icon = Glyph(icon) };
                option.Click += async (_, _) => await RunNodeCommand(node ?? selected, command);
                menu.Items.Add(option);
            }
            if (node != null && (node != root || node.Shape != 0)) Option(NodeCommand.Add, AddNodePath);
            if (node == null || node != root)
            {
                Option(NodeCommand.Duplicate, CopyPath);
                Option(NodeCommand.Template, CopyPath);
                if (node != null)
                {
                    menu.Items.Add(new Separator());
                    Option(NodeCommand.Remove, TrashPath);
                }
            }
            menu.Opening += (_, _) =>
            {
                foreach (var option in menu.Items.OfType<MenuItem>())
                    option.IsEnabled = (node ?? selected) is { } current && CanAct(current);
            };
            return menu;
        }
        addNode.Click += async (_, _) => await RunNodeCommand(selected, NodeCommand.Add);
        removeNode.Click += async (_, _) => await RunNodeCommand(selected, NodeCommand.Remove);
        duplicate.Flyout = NodeMenu(null);
        EnableNodeDrag(outline, workspace, () => Changed() || busy ? null : document, (a, b, side) =>
            RunAction(() => Restructure(a, null, b, side)));
        async Task Apply()
        {
            var current = ActiveField()!;
            var config = document!;
            if (!field.IsReadOnly) { await Restructure(current, field.Text ?? ""); return; }
            var display = config.Paths[selected!];
            var updated = config.EncodeField(current, value.Text ?? "", editType);
            string text;
            if (replacing)
            {
                if (!await ConfirmDiscard(message: Ui.Text("Нельзя подтвердить целостность исходного документа. Выбранное значение будет заменено, а SOPS пересчитает MAC. Удалённые поля и изменения открытых значений могут остаться незамеченными. Проверьте остальные данные. Перед сохранением Studio создаст резервную копию рядом с файлом."),
                    title: Ui.Text("Восстановление значения"), discard: "Восстановить", keep: "Отмена")) return;
                if (pendingSystemLock || !manager.IsOpen || document != config) return;
                var recovery = config.ReplacementSource(current, beforeSourceEdit?.Text ?? "")
                    ?? config.ReplacementSource(current, tab.Baseline);
                if (recovery is { } copy)
                {
                    await manager.ReadConfiguration(copy.Document, CurrentKey(), copy.Field);
                    if (pendingSystemLock) return;
                    text = await manager.EditConfiguration(copy.Document, CurrentKey(), copy.Field, updated);
                }
                else text = await manager.RecoverConfiguration(config, CurrentKey(), current, updated);
            }
            else text = config.Sealed ? await manager.EditConfiguration(config, CurrentKey(), current, updated)
                : config.Text[..current.Start] + updated + config.Text[current.End..];
            if (pendingSystemLock) return;
            Configuration check;
            try { check = new Configuration(text, syntax: config.Format); }
            catch (JsonIssue issue) { throw new InvalidDataException(issue.Message); }
            if (check.Root.Route(config.Paths[current])?.Last().Shape != 0) throw new InvalidDataException(Ui.Text("Проверьте значение поля."));
            if (replacing) tab.RecoveryOriginal ??= config.Text;
            var savedRules = tab.OpenPaths.ToArray();
            var dirtyRules = tab.RulesChanged;
            SetText(text);
            await Parse();
            if (dirtyRules) { tab.OpenPaths = new(savedRules); tab.RulesChanged = true; }
            if (root?.Route(display) is { } chain) ShowRoute(chain);
            SetStatus(Ui.Text("Изменения применены. Сохраните файл или скопируйте результат."));
        }
        void Highlight(int start, int end)
        {
            lines.Reveal(start);
            input.CaretIndex = start;
            input.SelectionStart = start;
            input.SelectionEnd = end;
        }
        void JumpToError()
        {
            treeMode.IsChecked = false;
            CloseEditorDrawer();
            input.Focus();
            Highlight(offset, Math.Min(offset + 1, jsonText.Length));
        }
        syntaxError.Click += (_, _) => JumpToError();
        error.Click += (_, _) => JumpToError();
        lines.Marker.Click += (_, _) => JumpToError();

        void ShowBreadcrumbs(Configuration config, JsonItem node)
        {
            breadcrumbs.Children.Clear();
            int prefix = 0;
            foreach (var part in config.Chain(node))
            {
                var address = config.Paths[part];
                var segment = address[prefix..];
                prefix = address.Length;
                if (segment.StartsWith('.'))
                {
                    var dot = Label(".", 16);
                    dot.VerticalAlignment = VerticalAlignment.Center;
                    dot.Classes.Add("secondary");
                    breadcrumbs.Children.Add(dot);
                    segment = segment[1..];
                }
                var label = Label(segment, 16);
                label.VerticalAlignment = VerticalAlignment.Center;
                if (part == node)
                {
                    label.Margin = new Thickness(4, 0);
                    breadcrumbs.Children.Add(label);
                    continue;
                }
                Paint(label, TextBlock.ForegroundProperty, "AccentInk");
                label.TextDecorations = TextDecorations.Underline;
                var link = new Button { Content = label, Padding = new Thickness(4, 3), MinWidth = 0 };
                link.Classes.Add("footerTool");
                var hint = Ui.Text("Перейти к узлу") + " " + address;
                ToolTip.SetTip(link, hint);
                AutomationProperties.SetName(link, hint);
                link.Click += async (_, _) => await RunNavigation(() =>
                {
                    if (root?.Route(address) is { } route) VisitNode(route[^1]);
                    SetStatus("");
                    return Task.CompletedTask;
                });
                breadcrumbs.Children.Add(link);
            }
            if (node.Shape != 0) return;

            var path = config.Paths[node];
            var copyFieldPath = SecretIcon(
                "M7 7H11V9H7A3 3 0 0 0 7 15H11V17H7A5 5 0 0 1 7 7Z M8 11H16V13H8Z M17 7H13V9H17A3 3 0 0 1 17 15H13V17H17A5 5 0 0 0 17 7Z",
                Ui.Text("Копировать путь к полю") + " · " + path);
            copyFieldPath.Click += async (_, _) => await RunAction(async () =>
            {
                if (pendingSystemLock || body != host || selected != node || document != config || input.Text != config.Text) return;
                await CopyText(path);
                if (!pendingSystemLock) SetStatus(Ui.Text("Путь к полю скопирован."));
            });
            breadcrumbs.Children.Add(copyFieldPath);
        }

        void Inspect(JsonItem node, JsonItem? childToEdit = null)
        {
            if (document == null) return;
            selected = node;
            inlineChild = childToEdit;
            replacing = false;
            var active = childToEdit ?? node;
            headerSlot.Child = null;
            if (editingBlock.Parent is StackPanel previousRows) previousRows.Children.Remove(editingBlock);
            value.PasswordChar = '\0';
            fieldError.IsVisible = false;
            revealed = false;
            field.IsReadOnly = value.IsReadOnly = true;
            originalType = active.Shape == 0 ? document.FieldType(active) : NodeType.String;
            typeMenu.Items.OfType<MenuItem>().Single(m => Equals(m.Tag, NodeType.Null)).IsVisible = document.AllowsNull(active);
            SelectType(originalType);
            string Name(JsonItem n) => document.Parent(n)?.Shape == '[' ? "[" + n.Name + "]" : n.Name;
            field.Text = Name(active);
            ShowBreadcrumbs(document, node);
            selection.Text = string.Join(Environment.NewLine, node.Comments);
            selection.IsVisible = node.Comments.Count != 0;
            childLocks.Clear();
            entries.Children.Clear();
            inspector.Offset = default;
            string Summary(JsonItem n) => n.Shape == 0 ? document.Encrypted(n) ? document.Display(n) : document.EditorValue(n) :
                Ui.Text(n.Shape == '[' ? "Массив" : "Объект") + " · " + Ui.ItemCount(n.Children.Count);
            value.Text = originalValue = Summary(active);
            if (childToEdit == null) headerSlot.Child = editingBlock;
            else
            {
                TextBox Heading(string text) => new() { Text = text, IsReadOnly = true, MinHeight = 38,
                    VerticalContentAlignment = VerticalAlignment.Center };
                headerSlot.Child = FieldRow(Heading(Name(node)), Heading(Summary(node)), new Border());
            }
            foreach (var child in node.Children.Take(150))
            {
                if (child == childToEdit)
                {
                    entries.Children.Add(editingBlock);
                    continue;
                }
                var link = new Button { Content = Label(node.Shape == '[' ? "[" + child.Name + "]" : child.Name, 14),
                    MinHeight = 38, HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Left };
                var editName = SecretIcon(EditPath, Ui.Text("Изменить имя") + " · " + child.Name);
                editName.IsVisible = node.Shape == '{';
                var preview = new TextBox { Text = Summary(child), IsReadOnly = true, VerticalContentAlignment = VerticalAlignment.Center };
                var go = SecretIcon(child.Shape == 0 ? EditPath : "M8 4L16 12L8 20L6 18L12 12L6 6Z",
                    Ui.Text(child.Shape == 0 ? "Изменить значение" : "Открыть") + " · " + child.Name);
                var eye = SecretIcon(EyePath, Ui.Text("Раскрыть") + " · " + child.Name);
                bool visible = false;
                AutomationProperties.SetName(preview, Ui.Text("Значение") + " · " + document.Paths[child]);
                eye.IsVisible = Masked(child);
                Button trailing = go;
                if (child.Shape == 0)
                {
                    preview.CopyingToClipboard += CopySelection;
                    var copyChild = SecretIcon(CopyPath, Ui.Text("Копировать значение") + " · " + child.Name);
                    copyChild.Click += async (_, _) => await RunAction(() => CopyValue(child));
                    preview.InnerRightContent = Row(eye, copyChild, go);
                    trailing = SecretIcon(LockIcon, "");
                    trailing.IsVisible = tab.Sops;
                    childLocks.Add((trailing, child));
                    trailing.Click += async (_, _) => await RunAction(() => ToggleProtection(child));
                }
                int index = entries.Children.Count;
                link.Click += async (_, _) => await RunAction(() => ChooseChild(index, false));
                editName.Click += async (_, _) => await RunAction(() => ChooseChild(index, true, true));
                go.Click += async (_, _) => await RunAction(() => ChooseChild(index, child.Shape == 0));
                eye.Click += async (_, _) => await RunAction(async () =>
                {
                    var config = document;
                    if (config == null || selected != node || !Masked(child)) return;
                    if (visible) preview.Text = config.Display(child);
                    else if (!await ReadSecret(child, text => preview.Text = text)) return;
                    visible = !visible;
                    eye.Content = Glyph(visible ? HiddenPath : EyePath);
                    var hint = Ui.Text(visible ? "Скрыть" : "Раскрыть") + " · " + child.Name;
                    ToolTip.SetTip(eye, hint);
                    AutomationProperties.SetName(eye, hint);
                    SetStatus("");
                });
                editName.HorizontalAlignment = HorizontalAlignment.Right;
                editName.VerticalAlignment = VerticalAlignment.Center;
                editName.Margin = new Thickness(0, 0, 2, 0);
                if (editName.IsVisible) link.Padding = new Thickness(10, 4, 38, 4);
                var keyCell = new Grid { Children = { link, editName } };
                entries.Children.Add(FieldRow(keyCell, preview, trailing));
            }
            RefreshLocks();
            RefreshView();
            if (node.Shape != 0)
            {
                lines.SetRange(node.Start, node.End);
                if (!updatingTree) { lines.Reveal(node.Start); input.CaretIndex = node.Start; input.ClearSelection(); }
            }
            else
            {
                lines.ClearRange();
                if (!updatingTree) Highlight(node.Start, node.End);
            }
        }
        async Task ChooseChild(int index, bool edit, bool renameChild = false)
        {
            if (!await FinishEdit() || selected == null || selected.Children.Count <= index) return;
            var target = selected.Children[index];
            if (!edit) { VisitNode(target); return; }
            var offset = inspector.Offset;
            Inspect(selected, target);
            inspector.Offset = offset;
            if (renameChild) await EditName();
            else await EditValue();
        }
        async Task MoveValue(int step)
        {
            if (selected == null || inlineChild == null) return;
            int count = entries.Children.Count;
            int start = selected.Children.IndexOf(inlineChild);
            for (int n = 1; n < count; n++)
            {
                int index = (start + step * n + count) % count;
                if (selected.Children[index].Shape != 0) continue;
                await ChooseChild(index, true);
                return;
            }
            await FinishEdit();
        }
        async Task EditValue()
        {
            if (selected == null || document == null) return;
            var target = ActiveField()!;
            if (!Masked(target) && !await EnsureKey(target) || ActiveField() != target) return;
            if (Masked(target) && !revealed)
            {
                fieldError.IsVisible = false;
                await Reveal();
                if (pendingSystemLock || !manager.IsOpen || ActiveField() != target) return;
                if (!revealed)
                {
                    if (keys.SelectedItem is not SecretTitle || !fieldError.IsVisible) return;
                    replacing = true;
                    value.PasswordChar = '●';
                    value.Text = originalValue = "";
                    ShowFieldError(Ui.Text("Введите новое значение. Остальные поля должны пройти проверку SOPS."));
                }
            }
            value.IsReadOnly = false;
            RefreshView();
            Dispatcher.UIThread.Post(() =>
            {
                if (body != host || value.IsReadOnly || pendingSystemLock || tab.Protected) return;
                value.Focus();
                value.SelectAll();
                value.BringIntoView();
            }, DispatcherPriority.Input);
            SetStatus("");
        }
        pencil.Click += async (_, _) => await RunAction(EditValue);
        async Task EditName()
        {
            if (Editing() || !await EnsureKey(ActiveField())) return;
            field.IsReadOnly = false;
            RefreshView();
            Dispatcher.UIThread.Post(() => { field.Focus(); field.SelectAll(); }, DispatcherPriority.Input);
        }
        rename.Click += async (_, _) => await RunAction(EditName);

        void ShowValueMenu(JsonItem node)
        {
            var revision = previewRevision;
            bool Current() => revision == previewRevision && previewValues?.ContainsKey(node) == true &&
                !tab.Tree && !busy && !pendingSystemLock && manager.IsOpen && body == host &&
                document?.Text == input.Text && !Changed();
            var copySecret = new MenuItem { Header = Ui.Text("Копировать значение"), Icon = Glyph(CopyPath) };
            copySecret.Click += async (_, _) =>
            {
                if (Current()) await RunAction(() => CopyText(previewValues![node], suggestBase64: true));
            };
            var editSecret = new MenuItem { Header = Ui.Text("Редактировать"), Icon = Glyph(EditPath) };
            editSecret.Click += (_, _) =>
            {
                if (!Current()) return;
                sourceEdit = new SourceValueEdit(document!, node, previewValues!);
                input.SetValue(SourcePresenter.PreviewsProperty, sourceEdit.Previews(input.Text!.Length));
                ResetNode();
                input.Focus();
                Highlight(sourceEdit.Start, sourceEdit.End(input.Text.Length));
            };
            var menu = new MenuFlyout { Items = { copySecret }, Placement = PlacementMode.Pointer };
            if (Base64Text.LooksEncoded(previewValues![node]))
            {
                var decoded = new MenuItem { Header = Ui.Text("Копировать декодированный текст"), Icon = Glyph(CopyPath) };
                decoded.Click += async (_, _) =>
                {
                    if (Current() && Base64Text.Decode(previewValues![node], out var text) == Base64Text.Result.Text)
                        await RunAction(() => CopyText(text));
                };
                menu.Items.Add(decoded);
            }
            menu.Items.Add(editSecret);
            FlyoutBase.SetAttachedFlyout(input, menu);
            FlyoutBase.ShowAttachedFlyout(input);
        }

        input.AddHandler(PointerReleasedEvent, (_, e) =>
        {
            if (e.InitialPressMouseButton != MouseButton.Left || Changed() || input.SelectionStart != input.SelectionEnd ||
                document == null || input.Text != document.Text || e.Source is Avalonia.Controls.Primitives.Thumb) return;
            if (sourceEdit != null && !input.IsReadOnly) return;
            if (previewValues != null && lines.PreviewOffset(e) is int offset &&
                document.AtOffset(offset) is { } preview && preview.Start == offset && previewValues.ContainsKey(preview))
            {
                e.Handled = true;
                ShowValueMenu(preview);
                return;
            }
            if (document.AtOffset(input.CaretIndex) is not { } hit) return;
            updatingTree = true;
            try { VisitNode(hit); }
            finally { updatingTree = false; }
        }, Avalonia.Interactivity.RoutingStrategies.Bubble, true);
        void RefreshLocks()
        {
            if (document == null || !tab.Sops) return;
            void Update(Button button, JsonItem leaf)
            {
                var address = document.Paths[leaf];
                var protect = !tab.OpenPaths.Contains(address);
                var hint = Ui.Text(protect ? "Оставить значение открытым" : "Шифровать значение");
                var icon = Glyph(protect ? LockIcon : openLock);
                if (protect) Paint(icon, PathIcon.ForegroundProperty, "AccentInk");
                button.Content = icon;
                ToolTip.SetTip(button, hint);
                AutomationProperties.SetName(button, hint + " · " + address);
            }
            if (ActiveField() is { } active && active.Shape == 0) Update(fieldLock, active);
            else AutomationProperties.SetName(fieldLock, "");
            foreach (var (button, leaf) in childLocks) Update(button, leaf);
        }
        fieldLock.Click += async (_, _) =>
        {
            if (ActiveField() is { } active) await RunAction(() => ToggleProtection(active));
        };
        async Task ToggleProtection(JsonItem leaf)
        {
            var config = document;
            if (config == null || !tab.Sops || Changed() || leaf.Shape != 0 || !config.Paths.TryGetValue(leaf, out var address)) return;
            var plan = new HashSet<string>(tab.OpenPaths);
            var protect = plan.Remove(address);
            if (!protect) plan.Add(address);
            config.OpenPattern(plan);
            if (!protect && !await ConfirmDiscard(null, address + "\n\n" +
                Ui.Text("Значение будет видно в исходном тексте даже при блокировке хранилища. На диске файл изменится только после сохранения. Продолжить?"), Ui.Text("Открытые значения"))) return;
            if (pendingSystemLock || document != config) return;
            if (config.Sealed)
            {
                var location = selected == null ? null : config.Paths[selected];
                var scroll = inspector.Offset;
                var text = await manager.ProtectConfiguration(config, CurrentKey(), plan);
                if (pendingSystemLock || !manager.IsOpen || document != config) return;
                tab.RulesChanged = false;
                SetText(text);
                await Parse();
                if (location != null && root?.Route(location) is { } chain)
                {
                    updatingTree = true;
                    try { ShowRoute(chain); }
                    finally { updatingTree = false; inspector.Offset = scroll; }
                }
                SetStatus(Ui.Text("Изменения применены. Сохраните файл или скопируйте результат."));
                return;
            }
            tab.OpenPaths = plan;
            tab.RulesChanged = plan.Count > 0;
            RefreshLocks();
            RefreshView();
            SetStatus(tab.RulesChanged ? Ui.Text("Правила будут применены при сохранении или копировании.") : "");
        }
        async Task CloseInspector()
        {
            if (!await FinishEdit()) return;
            if (selected != null && document != null) RememberPage(tabId: tab.Id, node: document.Paths[selected]);
            outline.SelectedItem = null;
            ResetNode();
            RememberPage(tabId: tab.Id);
        }
        close.Click += async (_, _) => await RunAction(CloseInspector);
        shade.PointerPressed += async (_, _) => await RunAction(CloseInspector);
        void Populate(JsonItem node, TreeViewItem view, int target = 0)
        {
            // Materialize a page of siblings on expansion, including a distant search hit.
            if (view.Items.OfType<TreeViewItem>().Any(t => t.Tag == node.Children[target])) return;
            view.Items.Clear();
            int start = target / 150 * 150;
            void Jump(int index, string caption)
            {
                var more = new Button { Content = caption };
                more.Click += (_, _) => Populate(node, view, index);
                view.Items.Add(more);
            }
            if (start > 0) Jump(start - 1, Ui.Text("Предыдущие элементы"));
            int end = Math.Min(start + 150, node.Children.Count);
            for (int i = start; i < end; i++)
            {
                var child = node.Children[i];
                var suffix = node.Shape == '[' ? $"[{i}]" : child.Name.Length == 0 || child.Name.IndexOfAny(['.', '[', ']']) >= 0
                    ? "[" + System.Text.Json.JsonSerializer.Serialize(child.Name) + "]" : "." + child.Name;
                view.Items.Add(Make(child, paths[node] + suffix, node.Shape == '[' ? $"[{i}]" : child.Name));
            }
            if (end < node.Children.Count) Jump(end, Ui.Text("Следующие элементы"));
        }
        TreeViewItem Make(JsonItem node, string address, string name)
        {
            paths[node] = address;
            if (document!.Encrypted(node)) name = "🔒 " + name;
            var prefix = (name.Length > 120 ? name[..120] + "…" : name) + "   ";
            var title = Label(prefix + (previewValues?.GetValueOrDefault(node) ?? document.Display(node)), 14);
            if (document.Encrypted(node)) secretRows[node] = (title, prefix);
            var header = new StackPanel { Children = { title } };
            if (node.Comments.Count > 0)
            {
                var comments = string.Join("  ", node.Comments);
                var note = Label(comments.Length > 180 ? comments[..180] + "…" : comments, 13);
                note.Classes.Add("secondary");
                header.Children.Add(note);
            }
            var row = new Border { Child = header, Tag = node, Padding = new Thickness(2, 4), Background = Brushes.Transparent };
            Paint(row, Border.BorderBrushProperty, "AccentInk");
            var item = new TreeViewItem { Header = row, Tag = node };
            var menu = NodeMenu(node);
            item.ContextFlyout = menu;
            item.DetachedFromVisualTree += (_, _) => menu.Hide();
            views[node] = item;
            if (node.Children.Count > 0)
            {
                item.Items.Add("…");
                item.PropertyChanged += (_, e) =>
                {
                    if (e.Property == TreeViewItem.IsExpandedProperty && item.IsExpanded && item.Items[0] is string)
                        Populate(node, item);
                };
            }
            return item;
        }
        outline.SelectionChanged += async (_, _) =>
        {
            if (syncing || outline.SelectedItem is not TreeViewItem { Tag: JsonItem node } || !paths.ContainsKey(node)) return;
            if (Changed() && selected != null)
            {
                syncing = true;
                if (views.TryGetValue(selected, out var previous)) outline.SelectedItem = previous;
                syncing = false;
                if (busy || document == null) return;
                // Applying rebuilds the tree. Resolve the destination again, including children of a renamed node.
                var chain = document.Chain(node);
                var address = document.Paths[node];
                var suffix = chain.Contains(selected) ? address[document.Paths[selected].Length..] : null;
                await RunAction(async () =>
                {
                    if (!await FinishEdit() || document == null || root == null) return;
                    if (suffix != null && selected != null) address = document.Paths[selected] + suffix;
                    if (root.Route(address) is { } next) VisitNode(next[^1]);
                });
                return;
            }
            VisitNode(node);
        };

        void VisitNode(JsonItem node)
        {
            if (document == null) return;
            if (selected != null) RememberPage(tabId: tab.Id, node: document.Paths[selected]);
            ShowRoute(document.Chain(node));
            RememberPage(tabId: tab.Id, node: document.Paths[node]);
        }
        restoreNode = address =>
        {
            if (address != null && root?.Route(address) is { } route && views.ContainsKey(root))
                ShowRoute(route);
            else
            {
                outline.SelectedItem = null;
                ResetNode();
            }
            SetStatus("");
        };

        void Search(int step = 0)
        {
            if (Changed()) return;
            var query = path.Text ?? "";
            var text = input.Text ?? "";
            if (tab.ByPath) query = query.Trim();
            if (step == 0) { matches.Clear(); match = 0; }
            ResetNode();
            outline.SelectedItem = null;
            if (query.Length == 0)
            {
                if (!updatingTree && !input.IsFocused) input.ClearSelection();
                hint.Text = document == null ? "" : !tab.ByPath ? format : format + " · " + Ui.Text(format switch
                {
                    ".env" => "Поиск по имени переменной",
                    "INI" => "Путь к параметру: секция.ключ",
                    _ => "Индексы начинаются с 0"
                });
                return;
            }
            if (!tab.ByPath)
            {
                if (matches.Count == 0)
                {
                    for (int i = 0; (i = text.IndexOf(query, i, StringComparison.OrdinalIgnoreCase)) >= 0; i += query.Length)
                        matches.Add(i);
                }
                else match = (match + step + matches.Count) % matches.Count;
                if (matches.Count == 0)
                {
                    hint.Text = Ui.Text("Совпадений нет");
                    if (!updatingTree) input.ClearSelection();
                    return;
                }
                int position = matches[match];
                hint.Text = $"{match + 1} / {matches.Count}";
                if (root != null && jsonText == text && tab.Tree)
                {
                    var route = new List<JsonItem> { root };
                    while (route[^1].Children.FirstOrDefault(c => c.End > position) is { } child)
                    {
                        route.Add(child);
                        if (position < child.Start) break;
                    }
                    ShowRoute(route);
                }
                if (!updatingTree) Highlight(position, position + query.Length);
                return;
            }
            if (root == null || jsonText != text)
            {
                hint.Text = "";
                return;
            }
            if (document == null) return;
            var hits = document.SearchPath(query);
            if (hits.Length == 0)
            {
                hint.Text = Ui.Text("Элемент по этому пути не найден");
                if (!updatingTree) input.ClearSelection();
                return;
            }
            match = (match + step + hits.Length) % hits.Length;
            hint.Text = hits.Length > 1 ? $"{match + 1} / {hits.Length}" : format + " · " + Ui.Text("Элемент найден");
            ShowRoute(document.Chain(hits[match]));
        }

        void ShowRoute(List<JsonItem> chain)
        {
            for (int i = 0; i + 1 < chain.Count; i++)
            {
                var parent = chain[i];
                var item = views[parent];
                item.IsExpanded = true;
                Populate(parent, item, parent.Children.IndexOf(chain[i + 1]));
            }
            var target = views[chain[^1]];
            syncing = true;
            outline.SelectedItem = target;
            syncing = false;
            Inspect(chain[^1]);
            Dispatcher.UIThread.Post(() => target.BringIntoView(), DispatcherPriority.Loaded);
        }
        // A reformat of the loaded ciphertext is a presentation-only change. Record the
        // exact output so manual edits still go through the existing authenticated read.
        bool OriginalCiphertext(Configuration source) => source.Text == tab.Baseline ||
            tab.FormattedCiphertext is { } digest && SHA256.HashData(Encoding.UTF8.GetBytes(source.Text)).SequenceEqual(digest);

        async Task TransformSource(SourceAction action)
        {
            if (tab.Tree || !await FinishEdit() || pendingSystemLock ||
                document is not { } source || input.Text != source.Text || !source.Supports(action)) return;
            var text = await Task.Run(() => source.Transform(action));
            if (pendingSystemLock || tab.Protected || document != source || body != host || input.Text != source.Text) return;
            if (source.Text != text)
            {
                if (CurrentSyntax() == null && (source.Format == "YAML" || source.Flat))
                {
                    // A flow-style YAML document can look like JSON5 after compaction.
                    tab.Syntax = source.Format;
                    loading = true;
                    try { syntaxPicker.SelectedItem = source.Format; }
                    finally { loading = false; }
                }
                tab.FormattedCiphertext = source.Sealed && !tab.RulesChanged && OriginalCiphertext(source)
                    ? SHA256.HashData(Encoding.UTF8.GetBytes(text)) : null;
                settingText = true;
                try
                {
                    tab.Text = text;
                    input.Text = text;
                    input.ClearSelection();
                    input.CaretIndex = 0;
                    caption();
                }
                finally { settingText = false; }
                await Parse();
            }
            SetStatus("");
        }
        foreach (var (action, label) in new[] { (SourceAction.Format, "Форматировать"),
            (SourceAction.Compact, "Сжать"), (SourceAction.DecodeUnicode, "Декодировать Unicode") })
        {
            var item = new MenuItem { Header = Ui.Text(label), Tag = action };
            if (action == SourceAction.DecodeUnicode) ToolTip.SetTip(item, @"\u0417 → З");
            item.Click += async (_, _) => await RunAction(() => TransformSource(action));
            actions.Items.Add(item);
        }
        input.AddHandler(KeyDownEvent, async (_, e) =>
        {
            if (sourceEdit is not { } edit || e.Key != Key.Escape) return;
            e.Handled = true;
            input.Text = edit.Original;
            if (document?.Text != edit.Original) await Parse();
            if (sourceEdit != edit || document?.Text != edit.Original) return;
            input.ClearSelection();
            SetPreview(previewValues);
        }, Avalonia.Interactivity.RoutingStrategies.Tunnel);
        input.TextChanging += (_, _) =>
        {
            if (sourceEdit != null && !settingText && !loading)
            {
                var text = input.Text ?? "";
                // Backspace, Delete and word deletion can cross a selection boundary.
                if (!sourceEdit.Accepts(text))
                {
                    input.Text = tab.Text;
                    return;
                }
                input.SetValue(SourcePresenter.PreviewsProperty, sourceEdit.Previews(text.Length));
                UpdateSourceAccess();
            }
            else if (previewValues != null) MaskValues();
            if (settingText) return;
            if (!loading && document?.Sealed == true) beforeSourceEdit ??= document;
            if (input.IsFocused && !loading && tab.RulesChanged)
            {
                tab.OpenPaths.Clear();
                tab.RulesChanged = false;
                SetStatus(Ui.Text("После правки исходного текста шифруются все поля."));
            }
            root = null;
            tab.FormattedCiphertext = null;
            tab.Text = input.Text ?? "";
            caption();
        };
        async Task ChangeFileSettings(string file)
        {
            bool current = ProjectStore.Paths.Equals(file, tab.File);
            if (current && (Changed() || tab.RulesChanged))
                throw new InvalidOperationException(Ui.Text("Завершите редактирование поля."));
            var link = manager.Attachment(file);
            var syntax = current ? document?.Format ?? Configuration.FileFormat(file) : link?.Syntax;
            var key = current ? tab.KeyId : manager.ConfigurationKey(file);
            if (!await FileSettings(file, syntax, key, current ? tab.Sops : link?.Sops) || pendingSystemLock) return;
            foreach (var other in AllTabSets.SelectMany(s => s.Open.Concat(s.Closed)))
                if (ProjectStore.Paths.Equals(other.File, file)) other.KeyId = Guid.Empty;
            caption();
            if (!current) return;
            var saved = manager.Attachment(file);
            if (saved?.Sops == true && !tab.Sops) DisplaySops(true);
            Refresh(Guid.Empty);
            if (link?.Syntax != saved?.Syntax) await Parse();
            else if (selected != null && !Editing()) Inspect(selected);
        }
        attachment.Click += async (_, _) => await RunAction(async () =>
        {
            CloseEditorDrawer();
            if (tab.File != null) await ChangeFileSettings(tab.File);
        });
        syntaxPicker.SelectionChanged += async (_, _) =>
        {
            if (loading || tab.File != null) return;
            tab.Syntax = syntaxPicker.SelectedIndex > 0 ? Configuration.Formats[syntaxPicker.SelectedIndex - 1] : null;
            tab.OpenPaths.Clear();
            tab.RulesChanged = false;
            await Parse();
        };
        target.SelectionChanged += (_, _) => RefreshView();
        convert.Click += async (_, _) => await RunAction(ConvertDocument);
        string? CurrentSyntax() => tab.File == null ? tab.Syntax : manager.Attachment(tab.File)?.Syntax ?? Configuration.FileFormat(tab.File) ?? tab.Syntax;
        async Task StartTree(string text)
        {
            if (!string.IsNullOrWhiteSpace(input.Text)) return;
            if (CurrentSyntax() is ".env" or "INI")
            {
                var blank = new Configuration("", syntax: CurrentSyntax());
                var operation = await NodeDialog(blank, blank.Root, NodeCommand.Add);
                if (operation == null || pendingSystemLock) return;
                text = blank.EditChildren(blank.Root, operation, []).Result.Text;
            }
            SetText(text);
            await Parse();
            if (root != null) ShowRoute([root]);
            SetStatus("");
        }
        startFile.Click += async (_, _) => await RunAction(() => StartTree(""));
        startObject.Click += async (_, _) => await RunAction(() => StartTree("{}"));
        startArray.Click += async (_, _) => await RunAction(() => StartTree("[]"));
        async Task Parse()
        {
            if (sourceEdit == null) MaskValues();
            secretRows.Clear();
            parsing?.Cancel();
            using var next = new CancellationTokenSource();
            parsing = next;
            var source = jsonText = input.Text ?? "";
            input.SetValue(SourcePresenter.SyntaxProperty, CurrentSyntax() ?? format);
            root = null;
            document = null;
            ResetNode();
            copy.IsEnabled = tools.IsEnabled = false;
            outline.Items.Clear(); views.Clear(); paths.Clear();
            selection.Text = "";
            matches.Clear();
            match = 0;
            syntaxError.IsVisible = error.IsVisible = false;
            lines.SetError();
            hint.Text = "";
            try
            {
                if (string.IsNullOrWhiteSpace(source)) return;
                if (source.Length > 2_000_000) throw new JsonIssue(Ui.Text("Превышен лимит дерева"), 0);
                await Task.Delay(130, next.Token);
                var syntax = CurrentSyntax();
                var parsed = await Task.Run(() => new Configuration(source, next.Token, syntax), next.Token);
                if (next.IsCancellationRequested || source != input.Text) return;
                document = parsed;
                if (sourceEdit != null)
                {
                    previewValues = sourceEdit.Rebind(parsed);
                    if (tab.Tree) SetPreview(previewValues);
                }
                lines.SetDocument(parsed);
                root = parsed.Root;
                format = parsed.Format;
                input.SetValue(SourcePresenter.SyntaxProperty, format);
                if (Equals(target.SelectedItem, format)) target.SelectedIndex = format == "JSON" ? 2 : 0;
                if (parsed.Sealed)
                {
                    if (tab.File == null || manager.Attachment(tab.File)?.Sops != false) DisplaySops(true);
                    if (!tab.RulesChanged) tab.OpenPaths = parsed.Leaves(root).Where(n => !parsed.Encrypted(n)).Select(n => parsed.Paths[n]).ToHashSet();
                    if (loading || tab.FirstOpen) treeMode.IsChecked = true;
                }
                tab.FirstOpen = false;
                RefreshView();
                var first = Make(root, "$", "$");
                outline.Items.Add(first);
                first.IsExpanded = true;
                updatingTree = input.IsFocused;
                try { Search(); }
                finally { updatingTree = false; }
            }
            catch (OperationCanceledException) { }
            catch (JsonIssue issue) when (!next.IsCancellationRequested)
            {
                offset = issue.Offset;
                var (line, col) = issue.Position(source);
                var message = string.Format(Ui.Text("Строка {0}, столбец {1} · {2}"), line, col, issue.Message);
                lines.SetDocument(null);
                lines.SetError(line, message);
                error.Content = ErrorLabel(string.Format(Ui.Text("Строка {0}, столбец {1}"), line, col), 13);
                ToolTip.SetTip(error, message);
                diagnostic.Text = message;
                syntaxError.IsVisible = error.IsVisible = true;
                updatingTree = input.IsFocused;
                try { Search(); }
                finally { updatingTree = false; }
            }
            catch (JsonIssue) { }
            finally { if (parsing == next) parsing = null; }
        }
        import.Click += async (_, _) => await RunAction(ImportKey);
        copyValue.Click += async (_, _) => await RunAction(() => CopyValue(ActiveField()));
        reveal.Click += async (_, _) =>
        {
            if (value.IsReadOnly) await RunAction(Reveal);
            else { await Reveal(); value.Focus(); }
        };
        async Task<bool> FinishEdit()
        {
            if (!Editing() || selected == null) return true;
            if (pendingSystemLock || tab.Protected || document == null) return false;
            var offset = inspector.Offset;
            var groupPath = inlineChild == null ? null : document.Paths[selected];
            void Revert()
            {
                Inspect(selected!);
                inspector.Offset = offset;
                SetStatus("");
            }
            if (!Changed()) { Revert(); return true; }
            try
            {
                await Apply();
                if (groupPath != null && !Editing() && root?.Route(groupPath) is { } group)
                {
                    if (selected != group[^1]) ShowRoute(group);
                    inspector.Offset = offset;
                }
            }
            catch (Exception ex) when (ex is InvalidDataException or InvalidOperationException or System.Text.Json.JsonException)
            {
                fieldError.Text = ex is System.Text.Json.JsonException ? Ui.Text("Проверьте значение поля.") : ex.Message;
                AlignError();
                fieldError.IsVisible = true;
                SetStatus("");
                if (await ConfirmDiscard(message: fieldError.Text, title: Ui.Text("Неверный формат"),
                    discard: "Отменить правку", keep: "Продолжить редактирование"))
                {
                    Revert();
                    return true;
                }
            }
            if (!Editing()) return !pendingSystemLock;
            Dispatcher.UIThread.Post(() =>
            {
                if (body == host && Editing() && !tab.Protected && !pendingSystemLock)
                    (field.IsReadOnly ? value : field).Focus();
            }, DispatcherPriority.Input);
            return false;
        }
        finishConfigurationEdit = FinishEdit;
        void OnBlur(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
        {
            if (busy || !Editing()) return;
            var current = ActiveField();
            // Wait for focus to settle inside the type picker or reveal button.
            Dispatcher.UIThread.Post(async () =>
            {
                if (body != host || ActiveField() != current || busy || !Editing() || pendingSystemLock ||
                    pinDialog != null || tab.Protected || typeMenu.IsOpen ||
                    (field.IsReadOnly ? value : field).IsKeyboardFocusWithin) return;
                // Let a pressed button receive Click before RunAction disables the editor.
                if (FocusManager?.GetFocusedElement() is Button { IsPressed: true } button)
                {
                    void Released(object? sender, PointerReleasedEventArgs args)
                    {
                        button.RemoveHandler(PointerReleasedEvent, Released);
                        OnBlur(null, args);
                    }
                    button.AddHandler(PointerReleasedEvent, Released, Avalonia.Interactivity.RoutingStrategies.Bubble, true);
                    return;
                }
                await RunAction(FinishEdit);
            }, DispatcherPriority.Input);
        }
        editRow.AddHandler(LostFocusEvent, OnBlur, Avalonia.Interactivity.RoutingStrategies.Bubble, true);
        editRow.AddHandler(KeyDownEvent, async (_, e) =>
        {
            if (!Editing() || typeMenu.IsOpen || selected == null || busy) return;
            if (e.Key == Key.Escape)
            {
                e.Handled = true;
                var offset = inspector.Offset;
                Inspect(selected);
                inspector.Offset = offset;
                SetStatus("");
                return;
            }
            if (e.Source != value && e.Source != field) return;
            if (e.Key == Key.Enter && e.KeyModifiers == KeyModifiers.None)
            {
                e.Handled = true;
                await RunAction(FinishEdit);
            }
            else if (e.Key == Key.Tab && inlineChild != null &&
                     e.KeyModifiers is KeyModifiers.None or KeyModifiers.Shift)
            {
                e.Handled = true;
                await RunAction(() => MoveValue(e.KeyModifiers == KeyModifiers.Shift ? -1 : 1));
            }
        }, Avalonia.Interactivity.RoutingStrategies.Tunnel);
        content.Focusable = true;
        content.Background = Brushes.Transparent;
        content.PointerPressed += (_, e) =>
        {
            if (!e.Handled && Editing() && !new Rect(editRow.Bounds.Size).Contains(e.GetPosition(editRow)) && !typeMenu.IsOpen) content.Focus();
        };
        ToolTip.SetTip(saveFile, ShortcutTip(Ui.Text("Сохранить"), Key.S));
        ToolTip.SetTip(saveAs, ShortcutTip(Ui.Text("Сохранить как…"), Key.S, true));
        Task RequestSave(bool choose) => RunAction(() => Save(choose));
        saveConfiguration = RequestSave;
        saveFile.Click += async (_, _) => await RequestSave(false);
        saveAs.Click += async (_, _) => await RequestSave(true);
        openFile.Click += async (_, _) => await RunAction(ChooseFile);
        Refresh(Guid.Empty);
        input.TextChanged += async (_, _) => { if (!loading && input.Text != jsonText) await Parse(); };
        path.TextChanged += (_, _) => { tab.Query = path.Text ?? ""; Search(); };
        byPath.IsCheckedChanged += (_, _) =>
        {
            tab.ByPath = byPath.IsChecked == true;
            path.Watermark = Ui.Text(tab.ByPath ? "Поиск по пути" : "Поиск");
            Search();
        };
        path.Watermark = Ui.Text(tab.ByPath ? "Поиск по пути" : "Поиск");
        path.KeyDown += (_, e) =>
        {
            if (e.Key != Key.Enter) return;
            e.Handled = true;
            Search(e.KeyModifiers.HasFlag(KeyModifiers.Shift) ? -1 : 1);
        };
        if (tab.RequestUnlock)
        {
            tab.RequestUnlock = false;
            await UnlockConfiguration();
            if (pendingSystemLock) return;
        }
        async Task InitializeEditor()
        {
            if (body != host) return;
            input.CaretIndex = Math.Min(tab.Caret, input.Text?.Length ?? 0);
            input.Focus();
            await Parse();
            if (body != host || document == null) return;
            if (tab.Node != null && root?.Route(tab.Node) is { } route)
            {
                updatingTree = true;
                try { ShowRoute(route); }
                finally { updatingTree = false; }
                if (tab.Edit != null)
                {
                    var editor = tab.Rename ? field : value;
                    if (!tab.Rename && tab.EditType is { } savedType && (uint)savedType < types.Length &&
                        !document.Flat && (savedType != NodeType.Null || selected != null && document.AllowsNull(selected))) SelectType(savedType);
                    replacing = tab.ReplacingSecret && !tab.Rename && selected != null && Masked(selected);
                    editor.IsReadOnly = false;
                    editor.Text = tab.Edit;
                    editor.CaretIndex = Math.Min(tab.EditCaret, tab.Edit.Length);
                    tab.Edit = null;
                    if (!tab.Rename && selected != null && Masked(selected))
                        value.PasswordChar = '●';
                    if (document.Sealed && keys.SelectedItem == null)
                        SetStatus(Ui.Text("Выберите ключ age"));
                    RefreshView();
                    editor.Focus();
                }
            }
        }
        if (replaying) await InitializeEditor();
        else Dispatcher.UIThread.Post(async () => await InitializeEditor(), DispatcherPriority.Input);
    }
}
