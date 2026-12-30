using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;

namespace Skopka.Studio;

internal sealed partial class StudioWindow
{
    private const string CheckMark = "M1,8 L3,6 L7,10 L17,0 L19,2 L7,14 Z";
    private readonly MenuFlyout projectMenu = new();
    private readonly Button projectPicker = new()
    {
        HorizontalAlignment = HorizontalAlignment.Stretch,
        HorizontalContentAlignment = HorizontalAlignment.Stretch,
        Height = 38, Padding = new Thickness(10, 4)
    };
    private readonly TextBlock projectCaption = new()
    {
        VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis
    };
    private readonly PathIcon projectArrow = new()
    {
        Data = StreamGeometry.Parse("M0,2 L2,0 L8,6 L14,0 L16,2 L8,10 Z"),
        Width = 14, Height = 9, VerticalAlignment = VerticalAlignment.Center
    };
    private readonly Grid projectRow = new() { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto") };
    private readonly Border projectDot = ColorDot("#43B79B");

    private static Border ColorDot(string color) => new()
    {
        Width = 12, Height = 12, CornerRadius = new CornerRadius(4),
        Background = Brush.Parse(color), VerticalAlignment = VerticalAlignment.Center
    };

    private void BuildProjectPicker()
    {
        Grid.SetColumn(projectCaption, 1);
        Grid.SetColumn(projectArrow, 2);
        projectRow.Children.Add(projectDot);
        projectRow.Children.Add(projectCaption);
        projectRow.Children.Add(projectArrow);
        projectPicker.Content = projectRow;
        projectPicker.Flyout = projectMenu;
        projectMenu.Opened += (_, _) =>
        {
            if (projectMenu.Items.FirstOrDefault() is MenuItem { Header: TextBox query })
                Dispatcher.UIThread.Post(() => { if (projectMenu.IsOpen) query.Focus(); }, DispatcherPriority.Loaded);
        };
        projectMenu.Closed += (_, _) =>
        {
            if (projectMenu.Items.FirstOrDefault() is MenuItem { Header: TextBox query }) query.Clear();
        };
        projectPicker.VerticalContentAlignment = VerticalAlignment.Center;
        projectPicker.Cursor = new Avalonia.Input.Cursor(Avalonia.Input.StandardCursorType.Hand);
    }

    private void LayoutProjectPicker(bool compact)
    {
        projectCaption.IsVisible = !compact;
        projectArrow.Width = compact ? 10 : 14;
        projectArrow.Height = compact ? 6 : 9;
        projectRow.ColumnSpacing = compact ? 3 : 8;
        projectPicker.Padding = new Thickness(compact ? 4 : 10, 4);
        projectPicker.HorizontalContentAlignment = compact ? HorizontalAlignment.Center : HorizontalAlignment.Stretch;
    }

    private void RefreshProjects()
    {
        projectMenu.Hide();
        projectMenu.Items.Clear();
        projectCaption.Text = "";
        ToolTip.SetTip(projectPicker, null);
        AutomationProperties.SetName(projectPicker, Ui.Text("Выбор проекта"));

        var projects = manager.Projects;
        var unassigned = StudioProject.UnassignedOption;
        var active = manager.CurrentProject;
        projectCaption.Text = active?.Name ?? Ui.Text("Все проекты");
        projectDot.Background = Brush.Parse(active?.Color ?? "#43B79B");
        ToolTip.SetTip(projectPicker, $"{Ui.Text("Выбор проекта")} · {projectCaption.Text}");
        var rows = new List<(string, Control)>();
        if (projects.Length > 0)
        {
            var query = ProjectSearch(rows);
            query.Width = 292;
            projectMenu.Items.Add(new MenuItem { Header = query, StaysOpenOnClick = true });
        }
        void Add(string header, Func<Task> action, bool selected = false, string? color = null, StudioProject? project = null, bool keepsPage = false)
        {
            var item = new MenuItem { Header = header };
            if (color != null)
            {
                var name = Label(header);
                name.MaxWidth = 194;
                name.TextTrimming = TextTrimming.CharacterEllipsis;
                name.TextWrapping = TextWrapping.NoWrap;
                Control content = Row(ColorDot(color), name);
                if (project != null)
                {
                    var remove = new Button
                    {
                        Content = Glyph("M3 5H21V7H3Z M9 2H15V4H9Z M5 8H7V20H17V8H19V22H5Z M9 9H11V18H9Z M13 9H15V18H13Z"),
                        Background = Brushes.Transparent, Padding = new Thickness(6),
                        Cursor = new Avalonia.Input.Cursor(Avalonia.Input.StandardCursorType.Hand)
                    };
                    var hint = string.Format(Ui.Text("Удалить проект «{0}»?"), header);
                    ToolTip.SetTip(remove, hint);
                    AutomationProperties.SetName(remove, hint);
                    remove.Click += async (_, e) =>
                    {
                        e.Handled = true;
                        projectMenu.Hide();
                        await RunNavigation(() => RemoveProject(project));
                    };
                    content.VerticalAlignment = VerticalAlignment.Center;
                    content = Pair(content, remove, "*,Auto");
                    content.Width = 292;
                }
                item.Header = content;
                AutomationProperties.SetName(item, header);
            }
            if (selected)
            {
                item.Icon = new PathIcon { Data = StreamGeometry.Parse(CheckMark), Width = 17, Height = 13 };
                item.FontWeight = FontWeight.SemiBold;
            }
            item.Click += async (_, _) =>
            {
                projectMenu.Hide();
                if (keepsPage) await RunAction(action);
                else await RunNavigation(action);
            };
            projectMenu.Items.Add(item);
            if (color != null) rows.Add((header, item));
        }
        async Task Select(Guid? id)
        {
            if (section != sopsNav) { SwitchProject(id); return; }
            manager.SelectProject(id);
            ResetNavigation();
            await ConfigurationTool();
        }
        Add(Ui.Text("Все проекты"), () => Select(null), active == null, "#43B79B");
        Add(unassigned.Name, () => Select(Guid.Empty), active?.Id == Guid.Empty, unassigned.Color);
        if (projects.Length > 0) projectMenu.Items.Add(new Separator());
        foreach (var project in projects)
            Add(project.Name, () => Select(project.Id), project.Id == active?.Id, project.Color, project);
        projectMenu.Items.Add(new Separator());
        Add(Ui.Text("Создать проект"), () => EditProject(null), keepsPage: true);
        Add(Ui.Text("Управление проектами"), () => { ProjectList(); return Task.CompletedTask; });
    }

    private void SwitchProject(Guid? id)
    {
        manager.SelectProject(id);
        ResetNavigation();
        ClearDocument();
        if (section == projectPicker) Home();
        else AfterAuthentication();
    }

    private string ProjectSummary(StudioProject project) => manager.IsOpen
        ? string.Format(Ui.Text("Записей: {0} · Файлов: {1}"), project.Entries.Length, project.Files.Length)
        : string.Format(Ui.Text("Файлов: {0}"), project.Files.Length);

    private TextBox? projectListSearch;

    private void ProjectList()
    {
        var term = projectListSearch?.Text;
        ClearDocument();
        SelectSection(projectPicker);
        Page(Ui.Text("Проекты"));
        LimitPageWidth();
        var projects = manager.Projects;
        var active = manager.CurrentProject;
        body.Children.Add(Row(Action(Ui.Text("Создать проект"), () => EditProject(null), "accent"),
            LocalAction(Ui.Text("Все проекты"), () => SwitchProject(null))));
        if (projects.Length == 0) body.Children.Add(Label(Ui.Text("Создайте проект, чтобы объединить записи и файлы SOPS.")));
        var rows = new List<(string, Control)>();
        if (projects.Length > 0)
        {
            projectListSearch = ProjectSearch(rows);
            body.Children.Add(projectListSearch);
        }
        foreach (var project in projects)
        {
            var heading = Label(project.Name, 20);
            heading.FontWeight = FontWeight.SemiBold;
            var description = Label(project.Description);
            description.IsVisible = project.Description.Length > 0;
            Card(Pair(ColorDot(project.Color), heading, "Auto,*"), description,
                Label(ProjectSummary(project)),
                Row(LocalAction(project.Id == active?.Id ? Ui.Text("Открыть") : Ui.Text("Выбрать"),
                        () => SwitchProject(project.Id), project.Id == active?.Id ? "accent" : null),
                    Action(Ui.Text("Изменить"), () => EditProject(project)),
                    Action(Ui.Text("Удалить"), () => RemoveProject(project))));
            rows.Add((project.Name, body.Children[^1]));
        }
        if (projectListSearch != null) projectListSearch.Text = term;
    }

    private async Task<bool> ProjectDialog(string title, StackPanel fields, Control focus, System.Action save, string? expectedName = null, Func<bool>? dirty = null, string? submitLabel = null)
    {
        var dialog = PinWindow(title);
        dialog.Width = 520;
        var error = ErrorLabel("");
        error.IsVisible = false;
        var deleting = expectedName != null;
        var submit = new Button { Content = submitLabel ?? Ui.Text(deleting ? "Удалить" : "Сохранить"), IsDefault = !deleting };
        if (expectedName != null && focus is TextBox confirmation)
        {
            submit.IsEnabled = false;
            confirmation.TextChanged += (_, _) => submit.IsEnabled = confirmation.Text == expectedName;
        }
        submit.Classes.Add(deleting ? "danger" : "accent");
        var cancel = new Button { Content = Ui.Text("Отмена"), IsCancel = true };
        bool closing = false, confirming = false;
        dialog.Closing += async (_, e) =>
        {
            if (closing || pendingSystemLock || dirty?.Invoke() != true) return;
            e.Cancel = true;
            if (confirming) return;
            confirming = true;
            var discard = await ConfirmDiscard(dialog);
            confirming = false;
            if (discard || pendingSystemLock)
            {
                closing = true;
                dialog.Close(false);
            }
        };
        cancel.Click += (_, _) => dialog.Close(false);
        submit.Click += (_, _) =>
        {
            if (pendingSystemLock) return;
            try
            {
                save();
                closing = true;
                dialog.Close(true);
                return;
            }
            catch (System.Security.Cryptography.CryptographicException)
            { error.Text = Ui.Text("Не удалось открыть контейнер. Проверьте мастер-пароль."); }
            catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException or InvalidDataException)
            { error.Text = ex.Message; }
            error.IsVisible = true;
        };
        dialog.Content = new StackPanel
        {
            Margin = new Thickness(24), Spacing = 14,
            Children = { new ScrollViewer { Content = fields, MaxHeight = Math.Clamp(Height - 190, 260, 540) },
                error, Row(submit, cancel) }
        };
        dialog.Opened += (_, _) => Dispatcher.UIThread.Post(() => focus.Focus(), DispatcherPriority.Input);
        pinDialog = dialog;
        try { return await dialog.ShowDialog<bool>(this); }
        finally { pinDialog = null; SetStatus(""); }
    }

    private static TextBox ProjectSearch(IEnumerable<(string Name, Control Row)> rows)
    {
        var query = new TextBox { Watermark = Ui.Text("Найти проект") };
        AutomationProperties.SetName(query, query.Watermark);
        query.TextChanged += (_, _) =>
        {
            var term = query.Text?.Trim() ?? "";
            foreach (var (name, row) in rows)
                row.IsVisible = name.Contains(term, StringComparison.OrdinalIgnoreCase);
        };
        return query;
    }

    // Filter the popup rows only. Changing ItemsSource would also change the selected
    // project (and the folder or age key that depends on it) while the user is typing.
    private sealed class ProjectComboBox : ComboBox
    {
        private TextBox? search;
        public ProjectComboBox()
        {
            ItemsPanel = new FuncTemplate<Panel?>(() => new StackPanel());
            DropDownOpened += (_, _) => Dispatcher.UIThread.Post(() =>
            {
                if (IsDropDownOpen) search?.Focus();
            }, DispatcherPriority.Loaded);
            DropDownClosed += (_, _) => search?.Clear();
        }

        protected override Type StyleKeyOverride => typeof(ComboBox);
        protected override void OnApplyTemplate(TemplateAppliedEventArgs e)
        {
            base.OnApplyTemplate(e);
            if (e.NameScope.Find<Popup>("PART_Popup") is not { Child: { } content } popup) return;
            IEnumerable<(string, Control)> Rows()
            {
                for (int i = 0; i < ItemCount; i++)
                    if (Items[i] is StudioProject p && ContainerFromIndex(i) is { } row)
                        yield return (p.Name, row);
            }
            search = ProjectSearch(Rows());
            search.Margin = new Thickness(4);
            search.KeyDown += (_, args) =>
            {
                if (args.Key is not (Key.Enter or Key.Down)) return;
                if (Rows().FirstOrDefault(r => r.Item2.IsVisible).Item2 is { } first)
                {
                    if (args.Key == Key.Down) first.Focus();
                    else { SelectedIndex = IndexFromContainer(first); IsDropDownOpen = false; }
                }
                args.Handled = true;
            };
            DockPanel.SetDock(search, Dock.Top);
            popup.Child = null;
            popup.Child = new DockPanel { Background = Background, Children = { search, content } };
        }
    }

    private static ComboBox ProjectChoice(StudioProject[] options, string selected)
    {
        var picker = new ProjectComboBox
        {
            ItemsSource = options, SelectedItem = options.FirstOrDefault(p => p.Named(selected)) ?? options.FirstOrDefault(), HorizontalAlignment = HorizontalAlignment.Stretch,
            ItemTemplate = new FuncDataTemplate<StudioProject>((item, _) =>
                Row(ColorDot(item.Color), new TextBlock { Text = item.Name, MaxWidth = 370,
                    TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center }))
        };
        return picker;
    }

    private async Task RemoveProject(StudioProject project)
    {
        var activeId = manager.CurrentProject?.Id;
        if (projectTabs.TryGetValue(project.Id, out var tabs) && tabs.Open.Any(t => t.Dirty) &&
            !await ConfirmDiscard()) return;
        var options = manager.Projects.Where(p => p.Id != project.Id)
            .Prepend(StudioProject.UnassignedOption).ToArray();
        var transfer = new CheckBox { Content = Ui.Text("Перенести содержимое"), IsChecked = true };
        var destination = ProjectChoice(options, "");
        var choice = Labeled(Ui.Text("Перенести секреты и пути к файлам в"), destination);
        var confirmation = new TextBox();
        var prompt = string.Format(Ui.Text("Для подтверждения введите название проекта «{0}»"), project.Name);
        AutomationProperties.SetName(confirmation, prompt);
        var instruction = new SelectableTextBlock { Text = prompt, FontSize = 14, TextWrapping = TextWrapping.Wrap };
        var password = MasterInput();
        var credential = Labeled(Ui.Text("Мастер-пароль контейнера"), password);
        var hint = Label(Ui.Text("В «Без проекта» попадут только записи и пути без других привязок."), 14);
        var warning = Label(Ui.Text("Секреты и пути к файлам этого проекта будут удалены без возможности восстановления. Общие записи и файлы на диске сохранятся."), 14);
        warning.FontWeight = FontWeight.SemiBold;
        var fields = new StackPanel { Spacing = 12, Children = {
            Label(string.Format(Ui.Text("Удалить проект «{0}»?"), project.Name), 20),
            transfer, choice, hint, warning,
            new StackPanel { Spacing = 5, Children = { instruction, confirmation } }, credential } };
        void UpdateOptions()
        {
            choice.IsVisible = transfer.IsChecked == true;
            warning.IsVisible = !choice.IsVisible;
            hint.IsVisible = choice.IsVisible && destination.SelectedIndex == 0;
            credential.IsVisible = !hint.IsVisible && manager.Exists && !manager.IsOpen;
            password.Text = "";
        }
        UpdateOptions();
        transfer.IsCheckedChanged += (_, _) =>
        {
            confirmation.Text = "";
            UpdateOptions();
            confirmation.Focus();
        };
        destination.SelectionChanged += (_, _) =>
        {
            UpdateOptions();
            Dispatcher.UIThread.Post(() =>
            {
                if (credential.IsVisible && confirmation.Text == project.Name) password.Focus();
                else confirmation.Focus();
            }, DispatcherPriority.Input);
        };
        void Delete()
        {
            if (confirmation.Text != project.Name) throw new InvalidOperationException(Ui.Text("Название проекта не совпадает."));
            if (destination.SelectedItem is not StudioProject target) throw new InvalidOperationException(Ui.Text("Проект не найден."));
            var quickLocked = manager.ScreenLocked;
            try
            {
                if (credential.IsVisible) manager.Unlock(password.Text ?? "");
                if (transfer.IsChecked == true) manager.DeleteProject(project.Id, target.Id);
                else manager.DeleteProjectContents(project.Id, confirmation.Text);
            }
            finally
            {
                password.Text = "";
                if (credential.IsVisible && manager.IsOpen)
                {
                    if (quickLocked) manager.LockScreen();
                    else manager.Lock();
                }
            }
        }
        try
        {
            if (!await ProjectDialog(Ui.Text("Удалить проект"), fields, confirmation, Delete, project.Name)) return;
        }
        finally { password.Text = ""; }
        lastSopsFolders.Remove(project.Id);
        projectTabs.Remove(project.Id);
        var cleared = new WorkspaceTabs(project.Id);
        if (File.Exists(Path.Combine(preferences, cleared.FileName))) RememberTabs(cleared);
        if (section == projectPicker) ProjectList();
        else if (section == sopsNav) await ConfigurationTool();
        else if (section == secretsNav && manager.IsOpen) RefreshSecretList();
        else { ClearDocument(); AfterAuthentication(); }
    }

    private async Task EditProject(StudioProject? existing)
    {
        var project = existing ?? new StudioProject(Guid.Empty, "");
        var name = new TextBox { Text = project.Name };
        var description = new TextBox { Text = project.Description, AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, MaxHeight = 120 };
        var colors = new[] { "#43B79B", "#5595E8", "#A784DF", "#DF7894", "#E99151", "#D7B239",
            "#52C5D6", "#E06363", "#8BC34A", "#94A3B8", project.Color }.Distinct(StringComparer.OrdinalIgnoreCase);
        var palette = Row();
        var selectedColor = project.Color;
        foreach (var color in colors)
        {
            var mark = new PathIcon { Data = StreamGeometry.Parse(CheckMark), Width = 17, Height = 13,
                Foreground = Brushes.Black, IsVisible = color.Equals(selectedColor, StringComparison.OrdinalIgnoreCase) };
            var swatch = new Button
            {
                Width = 34, Height = 34, Padding = new Thickness(2),
                Content = new Border { Background = Brush.Parse(color), Width = 28, Height = 28,
                    CornerRadius = new CornerRadius(6), Child = mark },
                Cursor = new Avalonia.Input.Cursor(Avalonia.Input.StandardCursorType.Hand)
            };
            AutomationProperties.SetName(swatch, $"{Ui.Text("Цвет")} {color}");
            ToolTip.SetTip(swatch, color);
            swatch.Click += (_, _) =>
            {
                selectedColor = color;
                foreach (Button option in palette.Children)
                    if (option.Content is Border { Child: PathIcon icon }) icon.IsVisible = option == swatch;
            };
            palette.Children.Add(swatch);
        }
        var fields = new StackPanel { Spacing = 12, Children = {
            Labeled(Ui.Text("Название проекта"), name), Labeled(Ui.Text("Цвет"), palette),
            Labeled(Ui.Text("Описание"), description),
            Label(Ui.Text("Описание, название и пути проекта хранятся без шифрования."), 13) } };
        var paths = manager.AllFiles.Where(f => manager.FileOwner(f) is not { } owner || owner.Id == project.Id).Select(path => new CheckBox
        {
            Content = Label(manager.Attachment(path)?.DisplayName is { } title ? $"{title} · {path}" : path), Tag = path, IsChecked = project.Files.Contains(path)
        }).ToArray();
        void Membership(string title, CheckBox[] options)
        {
            if (options.Length == 0) return;
            var panel = new StackPanel { Spacing = 4 };
            foreach (var option in options) panel.Children.Add(option);
            fields.Children.Add(Labeled(title, panel));
        }
        CheckBox[] entries = [];
        if (existing != null && manager.IsOpen)
        {
            entries = manager.AllTitles.OrderBy(t => t.Name).Select(t => new CheckBox
            {
                Content = $"{t}  ·  {KindName(t.Kind)}", Tag = t.Id, IsChecked = project.Entries.Contains(t.Id)
            }).ToArray();
            Membership(Ui.Text("Мои секреты"), entries);
        }
        else if (existing != null)
            fields.Children.Add(Label(Ui.Text("Чтобы изменить состав секретов, разблокируйте контейнер в разделе «Мои секреты».")));
        Membership(Ui.Text("Файлы проекта"), paths);
        var title = existing == null ? Ui.Text("Создать проект") : Ui.Text("Изменить проект");
        if (!await ProjectDialog(title, fields, name, () =>
        {
            manager.SaveProject(project with
            {
                Name = name.Text ?? "", Description = description.Text?.Trim() ?? "", Color = selectedColor,
                Entries = entries.Where(o => o.IsChecked == true).Select(o => (Guid)o.Tag!).ToArray(),
                Files = paths.Where(o => o.IsChecked == true).Select(o => (string)o.Tag!).ToArray()
            });
        }, dirty: () => (name.Text ?? "") != project.Name || (description.Text ?? "") != project.Description ||
            selectedColor != project.Color || entries.Any(o => (o.IsChecked == true) != project.Entries.Contains((Guid)o.Tag!)) ||
            paths.Any(o => (o.IsChecked == true) != project.Files.Contains((string)o.Tag!)))) return;
        if (section == projectPicker) ProjectList();
        else RefreshProjects();
    }
}
