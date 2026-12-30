using System.Buffers.Binary;
using System.Text.Json;
using Avalonia.Automation;
using System.Security.Cryptography;
using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;

namespace Skopka.Studio;

internal sealed record AgentIdentity(string Algorithm, string Blob, string Comment)
{
    internal string Fingerprint => "SHA256:" + Convert.ToBase64String(SHA256.HashData(Convert.FromBase64String(Blob))).TrimEnd('=');
    internal string PublicKey => Algorithm + " " + Blob;

    internal static AgentIdentity? Parse(string text)
    {
        var fields = text.Trim().Split([' ', '\t'], 3, StringSplitOptions.RemoveEmptyEntries);
        if (fields.Length < 2) return null;
        try
        {
            var data = Convert.FromBase64String(fields[1]);
            if (data.Length <= fields[0].Length + 4 || BinaryPrimitives.ReadUInt32BigEndian(data) != fields[0].Length ||
                Encoding.ASCII.GetString(data, 4, fields[0].Length) != fields[0]) return null;
            return new(fields[0], Convert.ToBase64String(data), fields.Length == 3 ? fields[2] : "");
        }
        catch (FormatException) { return null; }
    }
}

internal sealed partial class StudioWindow
{
    internal IStudioAgent Agent { get; init; } = new LocalAgent();
    private AgentSelection? agentSelection;
    private AgentSnapshot? agentSnapshot;
    private string? agentProblem;

    private string AgentPreferences => Path.Combine(preferences, "ssh-agent.json");
    private AgentSelection LoadAgentSelection()
    {
        try
        {
            var saved = JsonSerializer.Deserialize<AgentSelection>(File.ReadAllText(AgentPreferences));
            if (saved != null && Enum.IsDefined(saved.Mode) && saved.Path != null) return saved;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { }
        return new();
    }

    private async Task ChangeAgent(AgentSelection selection)
    {
        agentSelection = selection;
        bool saved = true;
        try
        {
            Directory.CreateDirectory(preferences);
            AtomicFile.WriteText(AgentPreferences, JsonSerializer.Serialize(selection));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { saved = false; }
        await AgentTool();
        if (!saved) SetStatus(Ui.Text("Выбор агента действует только до закрытия Studio."), error: true);
    }

    private async Task AgentTool()
    {
        ClearDocument();
        SelectSection(agentNav);
        agentSelection ??= LoadAgentSelection();
        agentSnapshot = null;
        agentProblem = null;
        try { agentSnapshot = await Agent.List(agentSelection); }
        catch (InvalidOperationException ex) { agentProblem = ex.Message; }
        catch (Exception ex) when (ex is IOException or System.ComponentModel.Win32Exception or OperationCanceledException)
        { agentProblem = Ui.Text("Не удалось выполнить операцию. Проверьте службу ssh-agent и обновите список."); }
        ShowAgent();
    }

    private static string AgentName(AgentMode mode) => mode switch
    {
        AgentMode.Auto => Ui.Text("Автоматически"),
        AgentMode.Bitwarden => "Bitwarden",
        AgentMode.OpenSsh => "OpenSSH",
        _ => Ui.Text("Другой")
    };

    private TextBox? agentSearch;

    private void ShowAgent()
    {
        var term = agentSearch?.Text;
        Page(Ui.Text("SSH-агент"));
        LimitPageWidth(1440);
        var selected = agentSelection ??= LoadAgentSelection();
        var modes = new ComboBox { ItemsSource = Enum.GetValues<AgentMode>().Select(AgentName).ToArray(),
            SelectedIndex = (int)selected.Mode, HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Center };
        AutomationProperties.SetName(modes, Ui.Text("Выбор агента"));
        var custom = new TextBox { Text = selected.Path, Watermark = OperatingSystem.IsWindows()
            ? LocalAgent.WindowsPipe : "/run/user/1000/ssh-agent.sock", VerticalAlignment = VerticalAlignment.Center };
        AutomationProperties.SetName(custom, Ui.Text("Путь к агенту"));
        var refresh = Action(Ui.Text("Обновить"), () => selected.Mode == AgentMode.Custom
            ? ChangeAgent(selected with { Path = custom.Text?.Trim() ?? "" }) : AgentTool());
        modes.SelectionChanged += async (_, _) =>
        {
            if (modes.SelectedIndex >= 0 && (int)selected.Mode != modes.SelectedIndex)
                await RunAction(() => ChangeAgent(selected with { Mode = (AgentMode)modes.SelectedIndex }));
        };
        body.Children.Add(Pair(modes, refresh, "*,Auto"));
        if (selected.Mode == AgentMode.Custom)
        {
            body.Children.Add(custom);
            custom.KeyDown += (_, e) =>
            {
                if (e.Key == Avalonia.Input.Key.Enter) refresh.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            };
        }
        if (agentProblem != null)
        {
            Card(ErrorLabel(agentProblem));
            return;
        }
        if (agentSnapshot is not { } snapshot) return;
        var agentKeys = snapshot.Keys;
        var connection = Label(AgentName(snapshot.Provider) + "  ·  " + snapshot.Endpoint, 14);
        connection.Classes.Add("secondary");
        body.Children.Add(connection);
        var records = manager.SshRecords();
        var agentPage = body;
        int startOfResults = agentPage.Children.Count - 1;
        if (selected.Mode == AgentMode.Custom)
            custom.TextChanged += (_, _) =>
            {
                foreach (var child in agentPage.Children.Skip(startOfResults)) child.IsVisible = custom.Text?.Trim() == selected.Path;
            };
        if (!manager.IsOpen)
        {
            Card(Label(Ui.Text(snapshot.CanAdd ? "Откройте контейнер, чтобы сопоставить ключи и добавить ключ из «Моих секретов»."
                : "Разблокируйте контейнер для сопоставления с «Моими секретами».")),
                Action(manager.Exists ? Ui.Text("Разблокировать") : Ui.Text("Создать контейнер"),
                    () => manager.ScreenLocked ? UnlockWithPin() : manager.Exists ? OpenContainer() : CreateContainer(false)));
        }
        else if (snapshot.CanAdd)
        {
            var available = records.Where(r =>
                !agentKeys.Any(k => k.Blob == r.Key?.Blob)).Select(r => r.Title).ToArray();
            if (available.Length == 0) Card(Label(Ui.Text("Нет новых SSH-ключей для добавления.")));
            else
            {
                var choice = new ComboBox { ItemsSource = available, PlaceholderText = Ui.Text("Выберите SSH-ключ"),
                    HorizontalAlignment = HorizontalAlignment.Stretch, VerticalAlignment = VerticalAlignment.Center };
                Avalonia.Automation.AutomationProperties.SetName(choice, Ui.Text("Выберите SSH-ключ"));
                var add = Action(Ui.Text("Добавить в агент"), async () =>
                {
                    if (choice.SelectedItem is SecretTitle title) await AddToAgent(title);
                }, "accent");
                add.IsEnabled = false;
                choice.SelectionChanged += (_, _) => add.IsEnabled = choice.SelectedItem != null;
                Card(Label(Ui.Text("Из «Моих секретов»"), 17), Pair(choice, add, "*,Auto"));
            }
        }
        body.Children.Add(Label(Ui.Text("Ключи в агенте") + $" · {agentKeys.Length}", 19));
        body.Children.Add(Label(Ui.Text(snapshot.CanAdd
            ? "Из агента можно сохранить только публичные ключи. Блокировка Studio не удаляет ключи из агента."
            : snapshot.Provider == AgentMode.Bitwarden
                ? "Управляйте ключами в Bitwarden. Здесь можно скопировать или сохранить публичный ключ."
                : "Агент доступен только для чтения."), 14));
        if (agentKeys.Length != 0) AgentList(agentKeys, records, term);
    }

    private static Grid CardLayout(Control list, Control details, double width)
    {
        var grid = Pair(list, details);
        void Arrange()
        {
            bool split = grid.Bounds.Width >= width + 510;
            list.IsVisible = split || !details.IsVisible;
            grid.ColumnSpacing = split && details.IsVisible ? 18 : 0;
            grid.ColumnDefinitions[1].Width = new GridLength(split && details.IsVisible ? width : 0);
            Grid.SetColumn(details, split ? 1 : 0);
        }
        grid.SizeChanged += (_, _) => Arrange();
        details.PropertyChanged += (_, change) => { if (change.Property == IsVisibleProperty) Arrange(); };
        Arrange();
        return grid;
    }

    private void AgentList(AgentIdentity[] keys, (SecretTitle Title, AgentIdentity? Key)[] records, string? term)
    {
        var list = new ListBox { MaxHeight = 570 };
        list.Classes.Add("records");
        AutomationProperties.SetName(list, Ui.Text("Ключи в агенте"));
        var panel = new StackPanel { Spacing = 12 };
        var card = CardContent(panel);
        card.VerticalAlignment = VerticalAlignment.Top;
        card.IsVisible = false;
        var matches = records.ToLookup(r => r.Key?.Blob, r => r.Title);
        var colors = manager.Projects.ToDictionary(p => p.Name, p => p.Color, StringComparer.OrdinalIgnoreCase);
        foreach (var key in keys)
        {
            var matched = matches[key.Blob].FirstOrDefault();
            var name = matched == null ? string.Join(" ", key.Comment.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
                : matched.Project.Length == 0 ? matched.Name : $"{matched.Project} / {matched.Name}";
            var caption = Label(string.IsNullOrWhiteSpace(name) ? key.Algorithm : name, 14);
            var fingerprint = Label(key.Fingerprint, 13);
            foreach (var text in new[] { caption, fingerprint })
            {
                text.VerticalAlignment = VerticalAlignment.Center;
                text.TextWrapping = TextWrapping.NoWrap;
                text.TextTrimming = TextTrimming.CharacterEllipsis;
                ToolTip.SetTip(text, text.Text);
            }
            fingerprint.Classes.Add("secondary");
            var copy = SecretIcon(CopyPath, Ui.Text("Копировать") + " · " + Ui.Text("Публичный ключ"));
            copy.Click += async (_, _) => await RunAction(() => CopyText(key.PublicKey));
            var export = SaveKeyButton(SecretKind.Ssh, false, () => "agent-" + Convert.ToHexStringLower(
                SHA256.HashData(Convert.FromBase64String(key.Blob)))[..12], () => key.PublicKey, () => "", fromAgent: true);
            var algorithm = Label(key.Algorithm, 13);
            algorithm.VerticalAlignment = VerticalAlignment.Center;
            var row = Pair(Pair(caption, algorithm, "*,Auto"), Pair(fingerprint, Row(copy, export), "*,Auto"));
            var stripe = matched == null ? Brushes.Transparent : Brush.Parse(colors.GetValueOrDefault(matched.Project, "#94A3B8"));
            var line = new Border { Child = row, BorderThickness = new Thickness(4, 0, 0, 0),
                BorderBrush = stripe, Padding = new Thickness(10, 0, 6, 0) };
            list.Items.Add(new ListBoxItem { Tag = key, Content = line, BorderThickness = new Thickness(0), Padding = new Thickness(0, 2),
                HorizontalContentAlignment = HorizontalAlignment.Stretch });
        }
        list.SelectionChanged += (_, _) =>
        {
            panel.Children.Clear();
            if (list.SelectedItem is not ListBoxItem { Tag: AgentIdentity key }) { card.IsVisible = false; return; }
            var heading = Label(key.Algorithm, 19);
            heading.VerticalAlignment = VerticalAlignment.Center;
            panel.Children.Add(Pair(heading, CloseCardButton(() =>
            {
                list.SelectedIndex = -1;
                return Task.CompletedTask;
            }), "*,Auto"));
            void Detail(string name, string text, Func<Task>? copyValue = null)
            {
                var value = new TextBox { IsReadOnly = true, IsUndoEnabled = false, Text = text,
                    TextWrapping = TextWrapping.Wrap, MaxHeight = 100 };
                var copy = SecretIcon(CopyPath, Ui.Text("Копировать") + " · " + name);
                copy.Click += async (_, _) => await RunAction(copyValue ?? (() => CopyText(text)));
                InputTools(value, copy);
                panel.Children.Add(Labeled(name, value));
            }
            if (!string.IsNullOrWhiteSpace(key.Comment)) Detail(Ui.Text("Комментарий агента"), key.Comment);
            Detail(Ui.Text("Отпечаток"), key.Fingerprint);
            Detail(Ui.Text("Публичный ключ"), key.PublicKey);
            var found = matches[key.Blob].ToArray();
            if (manager.IsOpen && found.Length > 0)
            {
                var choice = new ComboBox { ItemsSource = found, SelectedIndex = 0, HorizontalAlignment = HorizontalAlignment.Stretch };
                panel.Children.Add(found.Length > 1 ? choice : Label(found[0].ToString()));
                SecretTitle? Current() => manager.IsOpen && !pendingSystemLock && choice.SelectedItem is SecretTitle title
                    ? manager.SshRecords().FirstOrDefault(r => r.Title.Id == title.Id && r.Key?.Blob == key.Blob).Title : null;
                Detail(Ui.Text("Приватный ключ"), Mask, async () =>
                {
                    if (Current() is { } title && manager.HasValue(title.Id, SecretField.Value))
                        await CopyField(title, new EntryField(Ui.Text("Приватный ключ"), null, SecretField.Value));
                });
                panel.Children.Add(LocalAction(Ui.Text("Открыть секрет"), () =>
                {
                    void FullCard(SecretTitle? title)
                    {
                        if (title == null || !manager.IsOpen || pendingSystemLock) return;
                        panel.Children.Clear();
                        ShowSecret(panel, title, FullCard, _ => { }, null, () =>
                        {
                            list.SelectedIndex = -1;
                            return Task.CompletedTask;
                        }, fromAgent: true);
                    }
                    FullCard(Current());
                    SetStatus("");
                }, "accent"));
            }
            else if (manager.IsOpen) panel.Children.Add(Label(Ui.Text("Нет совпадений в Studio")));
            card.IsVisible = true;
        };
        var search = new TextBox { Watermark = Ui.Text("Поиск по ключам агента") };
        agentSearch = search;
        AutomationProperties.SetName(search, search.Watermark);
        ToolTip.SetTip(search, ShortcutTip(search.Watermark, Avalonia.Input.Key.F));
        var empty = Label(Ui.Text("Ключи не найдены"), 14);
        empty.IsVisible = false;
        search.TextChanged += (_, _) =>
        {
            var query = search.Text?.Trim() ?? "";
            bool Has(string value) => value.Contains(query, StringComparison.OrdinalIgnoreCase);
            bool any = false;
            foreach (var item in list.Items.OfType<ListBoxItem>())
            {
                var key = (AgentIdentity)item.Tag!;
                item.IsVisible = Has(key.Comment) || Has(key.Algorithm) || Has(key.Fingerprint) || Has(key.PublicKey) ||
                    matches[key.Blob].Any(t => Has(t.Name) || Has(t.Project));
                if (!item.IsVisible && item.IsSelected) list.SelectedIndex = -1;
                any |= item.IsVisible;
            }
            empty.IsVisible = !any;
            list.IsVisible = any;
        };
        search.Text = term;
        var table = CardContent(search, empty, list);
        table.Padding = new Thickness(8);
        table.VerticalAlignment = VerticalAlignment.Top;
        var layout = CardLayout(table, card, 490);
        BindShortcut(layout, Avalonia.Input.Key.F, () =>
        {
            if (!table.IsVisible) list.SelectedIndex = -1;
            FocusSearch(search);
            return Task.CompletedTask;
        });
        body.Children.Add(layout);
    }

    private async Task AddToAgent(SecretTitle title)
    {
        if (!manager.IsOpen || pendingSystemLock || agentSnapshot is not { CanAdd: true, Provider: AgentMode.OpenSsh } target ||
            agentSelection == null || agentSelection.Mode is AgentMode.Custom or AgentMode.Bitwarden) return;
        var dialog = PinWindow(Ui.Text("Добавить в агент"));
        var add = new Button { Content = Ui.Text("Добавить в агент") };
        add.Classes.Add("accent");
        var cancel = new Button { Content = Ui.Text("Отмена"), IsCancel = true, IsDefault = true };
        add.Click += (_, _) => dialog.Close(true);
        cancel.Click += (_, _) => dialog.Close(false);
        dialog.Content = new StackPanel { Margin = new Thickness(24), Spacing = 14, Children = {
            Label(title.ToString(), 19), Label(target.Endpoint, 14), Label(Ui.Text("Передать приватный ключ агенту OpenSSH? Агент сможет использовать его и после блокировки Studio.")),
            Row(add, cancel) } };
        pinDialog = dialog;
        try { if (!await dialog.ShowDialog<bool>(this)) { SetStatus(""); return; } }
        finally { pinDialog = null; }
        if (!manager.IsOpen || pendingSystemLock) return;
        var bytes = Encoding.UTF8.GetBytes(manager.ReadValue(title.Id));
        KeyDraft? pair;
        try
        {
            var pass = manager.ReadValue(title.Id, SecretField.Passphrase);
            pair = await SecretGenerator.Import(bytes, SecretKind.Ssh, pass.Length == 0 ? null : pass);
        }
        finally { CryptographicOperations.ZeroMemory(bytes); }
        if (!manager.IsOpen || pendingSystemLock) return;
        var identity = AgentIdentity.Parse(pair?.Pair.Public ?? "");
        var stored = manager.Details(title.Id).PublicKey;
        if (pair == null || identity == null || stored.Length > 0 && AgentIdentity.Parse(stored)?.Blob != identity.Blob)
            throw new InvalidOperationException(Ui.Text("Проверьте приватный ключ, парольную фразу и соответствие публичному ключу."));
        var fresh = await Agent.List(agentSelection);
        if (!fresh.CanAdd || fresh.Peer != target.Peer || fresh.Provider != target.Provider || fresh.Endpoint != target.Endpoint)
            throw new InvalidOperationException(Ui.Text("Агент изменился. Обновите список и повторите выбор."));
        var exists = fresh.Keys.Any(k => k.Blob == identity.Blob);
        if (!manager.IsOpen || pendingSystemLock) return;
        if (!exists) await Agent.Add(fresh, pair.Pair.Private);
        if (!pendingSystemLock) await AgentTool();
        if (pendingSystemLock) return;
        if (agentSnapshot != null)
        {
            var confirmed = agentSnapshot.Keys.Any(k => k.Blob == identity.Blob);
            SetStatus(confirmed ? Ui.Text(exists ? "Ключ уже в агенте." : "Ключ добавлен в агент.")
                : Ui.Text("Агент не подтвердил добавление ключа."), error: !confirmed);
        }
    }
}
