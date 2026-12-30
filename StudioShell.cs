using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Styling;

namespace Skopka.Studio;

internal sealed partial class StudioWindow
{
    private readonly ScrollViewer work = new();
    private readonly Button homeNav = new(), sopsNav = new(), secretsNav = new(), settingsNav = new();
    private readonly Button agentNav = new();
    private const string JsonIcon = "M10 2H7Q4 2 4 5V9Q4 11 1 11V13Q4 13 4 15V19Q4 22 7 22H10V19H8Q7 19 7 18V15Q7 13 5 12Q7 11 7 9V6Q7 5 8 5H10Z M14 2H17Q20 2 20 5V9Q20 11 23 11V13Q20 13 20 15V19Q20 22 17 22H14V19H16Q17 19 17 18V15Q17 13 19 12Q17 11 17 9V6Q17 5 16 5H14Z";
    private const string AgentIcon = "M14 4A7 7 0 1 0 14 15L17 15V18H20V15H23V10H15A7 7 0 0 0 14 4Z M6 7A2.5 2.5 0 1 1 6 12A2.5 2.5 0 1 1 6 7Z";
    private Button? section;
    private const string HomeIcon = "M2,10 L12,2 L22,10 L20,12 L19,11 L19,22 L14,22 L14,15 L10,15 L10,22 L5,22 L5,11 L4,12 Z";
    private const string SecretsIcon = "M12 1 L22 5 V11 C22 17 17 21 12 23 C7 21 2 17 2 11 V5 Z M11 7 A2.7 2.7 0 0 0 10.8 12 L10 16 H14 L13.2 12 A2.7 2.7 0 0 0 11 7 Z";
    private const string SettingsIcon = "M10,2 H14 L14.7,4.6 L16.4,5.4 L18.8,4.2 L21.6,7 L20.3,9.4 L21,11 L23,11.6 V15 L20.6,15.7 L19.7,17.2 L20.8,19.5 L18,22 L15.6,20.7 L14,21.3 L13.4,23 H10 L9.3,20.7 L7.7,20 L5.3,21 L2.7,18.3 L4,15.9 L3.3,14 L1,13.4 V10 L3.6,9.3 L4.3,7.6 L3.3,5.3 L6,2.7 L8.3,4 L9.6,3.6 Z M12,7.5 A5,5 0 1 0 12,17.5 A5,5 0 1 0 12,7.5 Z";
    private const string LockIcon = "M5,10 L7,10 L7,7 A5,5 0 0 1 17,7 L17,10 L19,10 L19,22 L5,22 Z M9,10 L15,10 L15,7 A3,3 0 0 0 9,7 Z M11,14 L11,18 L13,18 L13,14 Z";

    private void Paint(AvaloniaObject target, AvaloniaProperty property, string token) =>
        target.Bind(property, this.GetResourceObservable(token));

    private readonly List<Action> sidebarLanguage = new();

    private void BuildShell()
    {
        bool dark = true;
        try { wrapLines = File.Exists(WrapPreference) && File.ReadAllText(WrapPreference) == "1"; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        try { restoreTabs = !File.Exists(RestoreTabsPreference) || File.ReadAllText(RestoreTabsPreference) != "0"; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        var themePath = Path.Combine(preferences, "theme.txt");
        try { dark = !File.Exists(themePath) || File.ReadAllText(themePath) != "light"; }
        catch (IOException) { }
        RequestedThemeVariant = dark ? ThemeVariant.Dark : ThemeVariant.Light;
        var shell = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*") };
        Paint(shell, Panel.BackgroundProperty, "Canvas");
        var side = new DockPanel { Margin = new Thickness(14, 24) };
        var brandName = new TextBlock { Text = "Skopka Studio", FontWeight = FontWeight.SemiBold,
            FontSize = 17, VerticalAlignment = VerticalAlignment.Center };
        var modeButton = new Button {
            Height = 32, MinWidth = 44, Padding = new Thickness(4),
            VerticalContentAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center, HorizontalContentAlignment = HorizontalAlignment.Center };
        modeButton.Classes.Add("footerTool");
        Task GoHome() { Home(); return Task.CompletedTask; }
        var logo = new Button { Content = Mark(), Padding = new Thickness(0), Width = 32, Height = 32 };
        logo.Classes.Add("footerTool");
        logo.Click += async (_, _) => await RunNavigation(GoHome);
        sidebarLanguage.Add(() =>
        {
            ToolTip.SetTip(logo, Ui.Text("Главная"));
            Avalonia.Automation.AutomationProperties.SetName(logo, "Skopka Studio · " + Ui.Text("Главная"));
        });
        var brand = Row(logo, brandName, historyBack);
        DockPanel.SetDock(brand, Dock.Top); side.Children.Add(brand);
        SetupTool(settingsNav, () => Ui.Text("Настройки"), SettingsIcon, Settings);
        var quick = SetupTool(screenLock, () => Ui.Text("Заблокировать секреты"), LockIcon, () => LockStudio(false));
        var full = SetupTool(fullLock, () => Ui.Text("Полностью заблокировать"), "M12,1 L21,5 V11 Q21,18 12,23 Q3,18 3,11 V5 Z M12,7 A2.5,2.5 0 0 0 11,11.8 L10,16 H14 L13,11.8 A2.5,2.5 0 0 0 12,7 Z", () => LockStudio(true));
        BindShortcut(shell, Key.L, quick);
        BindShortcut(shell, Key.L, full, PrimaryModifier | KeyModifiers.Shift);
        sidebarLanguage.Add(() => ToolTip.SetTip(screenLock, ShortcutTip(Ui.Text("Закрыть доступ к секретам"), Key.L)));
        sidebarLanguage.Add(() => ToolTip.SetTip(fullLock, ShortcutTip(Ui.Text("Закрыть контейнер · вход по мастер-паролю"), Key.L, true)));
        var credit = new HyperlinkButton
        {
            NavigateUri = new Uri("https://skopka.ru/"),
            FontSize = 12, HorizontalAlignment = HorizontalAlignment.Center,
            Cursor = new Avalonia.Input.Cursor(Avalonia.Input.StandardCursorType.Hand)
        };
        ToolTip.SetTip(credit, credit.NavigateUri.Host);
        var tools = Row(screenLock, fullLock, settingsNav, HelpButton());
        tools.HorizontalAlignment = HorizontalAlignment.Center;
        var footer = new StackPanel { Spacing = 8, Children = { editorToggle, tools, modeButton, credit } };
        DockPanel.SetDock(footer, Dock.Bottom); side.Children.Add(footer);
        SetupNav(homeNav, () => Ui.Text("Главная"), HomeIcon, GoHome);
        SetupNav(sopsNav, () => Ui.Text("Конфигурация"), JsonIcon, ConfigurationTool);
        SetupNav(agentNav, () => Ui.Text("SSH-агент"), AgentIcon, AgentTool);
        SetupNav(base64Nav, () => "Base64", Base64Icon, Base64Tool);
        SetupNav(secretsNav, () => Ui.Text("Мои секреты"), SecretsIcon, () => EnterSection(secretsNav));
        BuildProjectPicker();
        historyBack.Width = historyBack.Height = 28;
        historyBack.VerticalAlignment = VerticalAlignment.Center;
        if (historyBack.Content is PathIcon arrow) arrow.Width = arrow.Height = 15;
        historyBack.Click += async (_, _) => await MoveThroughHistory(-1);
        sidebarLanguage.Add(() =>
        {
            var name = Ui.Text("Назад по истории");
            ToolTip.SetTip(historyBack, ShortcutTip(name, OperatingSystem.IsMacOS() ? "⌘[" : "Alt+←"));
            Avalonia.Automation.AutomationProperties.SetName(historyBack, name);
        });
        foreach (var refresh in sidebarLanguage) refresh();
        mainNavigation.Children.AddRange([homeNav, sopsNav, secretsNav, agentNav, base64Nav]);
        editorToggle.Classes.Add("footerTool");
        editorToggle.Click += (_, _) => { showEditorMenu = !showEditorMenu; RefreshEditorMenu(); };
        editorToggle.Height = 36;
        editorToggle.VerticalContentAlignment = VerticalAlignment.Center;
        var header = new StackPanel { Margin = new Thickness(0, 0, 0, 8), Children = { projectPicker } };
        DockPanel.SetDock(header, Dock.Top);
        side.Children.Add(header);
        var menu = new StackPanel { Spacing = 8, Children = { mainNavigation, editorIcons, editorHost } };
        side.Children.Add(new ScrollViewer { Content = menu });
        RefreshEditorMenu();
        var rail = new Border { Child = side, BorderThickness = new Thickness(0, 0, 1, 0) };
        Paint(rail, Border.BackgroundProperty, "Surface"); Paint(rail, Border.BorderBrushProperty, "Line");
        Grid.SetColumnSpan(rail, 2);
        rail.HorizontalAlignment = HorizontalAlignment.Left;
        rail.ZIndex = 1;
        ConfigureSidebar(shell, side, rail, brand, brandName, modeButton, tools, credit);
        shell.Children.Add(rail);
        var main = new DockPanel();
        var statusBar = CopyStatusBar();
        DockPanel.SetDock(statusBar, Dock.Bottom); main.Children.Add(statusBar); main.Children.Add(work);
        Grid.SetColumn(main, 1);
        shell.Children.Add(main);
        AttachEditorDrawer(shell, main);
        Content = shell;
    }

    private enum SidebarMode { Expanded, Hover, Compact }
    private bool sidebarCompact;
    private bool wrapLines;
    private bool restoreTabs = true;
    private string RestoreTabsPreference => Path.Combine(preferences, "restore-tabs.txt");
    private string WrapPreference => Path.Combine(preferences, "wrap-lines.txt");

    private void ConfigureSidebar(Grid shell, DockPanel side, Border rail, StackPanel brand, TextBlock brandName,
        Button modeButton, StackPanel tools, HyperlinkButton credit)
    {
        var path = Path.Combine(preferences, "sidebar-mode.txt");
        var mode = SidebarMode.Expanded;
        try
        {
            if (Enum.TryParse<SidebarMode>(File.ReadAllText(path), out var saved) && Enum.IsDefined(saved)) mode = saved;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }

        var modeLabel = Label("", 12);
        modeLabel.Classes.Add("secondary");
        modeLabel.VerticalAlignment = VerticalAlignment.Center;
        var modeIcon = new PathIcon { Width = 17, Height = 17, VerticalAlignment = VerticalAlignment.Center };
        modeButton.Content = Row(modeIcon, modeLabel);
        relayoutMenu = Layout;
        void Layout()
        {
            sidebarCompact = mode == SidebarMode.Compact || (mode == SidebarMode.Hover &&
                !rail.IsPointerOver && !projectMenu.IsOpen && !editorDropdownOpen);
            LayoutEditorCommands();
            const int narrow = 60, wide = 212;
            // Only pinning reserves the full width. Hover expands over the workspace.
            shell.ColumnDefinitions[0].Width = new GridLength(mode == SidebarMode.Expanded ? wide : narrow);
            rail.Width = sidebarCompact ? narrow : wide;
            side.Margin = new Thickness(sidebarCompact ? 5 : 12, 24);
            brand.Orientation = sidebarCompact ? Orientation.Vertical : Orientation.Horizontal;
            brand.HorizontalAlignment = sidebarCompact ? HorizontalAlignment.Center : HorizontalAlignment.Left;
            brand.Spacing = sidebarCompact ? 2 : 6;
            brandName.IsVisible = !sidebarCompact;
            LayoutProjectPicker(sidebarCompact);
            brand.Margin = new Thickness(0, 0, 0, sidebarCompact ? 6 : 36);
            modeLabel.IsVisible = !sidebarCompact;
            credit.Content = sidebarCompact ? DateTime.Now.Year.ToString() : $"© {DateTime.Now.Year} Dev by SKOPka";
            tools.Orientation = sidebarCompact ? Orientation.Vertical : Orientation.Horizontal;
            tools.Spacing = sidebarCompact ? 2 : 3;
            foreach (var tool in tools.Children) tool.Height = sidebarCompact ? 36 : 44;
            screenLock.IsVisible = fullLock.IsVisible = !sidebarCompact || mode == SidebarMode.Compact;
            foreach (var nav in new[] { homeNav, sopsNav, secretsNav, agentNav, base64Nav })
            {
                if (nav.Content is StackPanel row) row.Children[1].IsVisible = !sidebarCompact;
                nav.HorizontalContentAlignment = sidebarCompact ? HorizontalAlignment.Center : HorizontalAlignment.Left;
            }
        }

        void UpdateModeButton()
        {
            var (label, icon) = mode switch
            {
                SidebarMode.Hover => ("Не закреплено", "M3,4 H8 V20 H3 Z M11,8 L13,6 L19,12 L13,18 L11,16 L15,12 Z"),
                SidebarMode.Compact => ("Узкая", "M3,4 H7 V20 H3 Z M12,6 L14,8 L10,12 L14,16 L12,18 L6,12 Z"),
                _ => ("Закреплено", "M2,4 H22 V20 H2 Z M4,6 V18 H9 V6 Z M11,6 V18 H20 V6 Z")
            };
            modeIcon.Data = StreamGeometry.Parse(icon);
            modeLabel.Text = Ui.Text(label);
            var title = Ui.Text("Режим боковой панели");
            ToolTip.SetTip(modeButton, $"{title} · {Ui.Text(label)}");
            Avalonia.Automation.AutomationProperties.SetName(modeButton, title);
            Avalonia.Automation.AutomationProperties.SetHelpText(modeButton, Ui.Text(label));
        }
        modeButton.Click += (_, _) =>
        {
            mode = mode switch { SidebarMode.Expanded => SidebarMode.Hover, SidebarMode.Hover => SidebarMode.Compact, _ => SidebarMode.Expanded };
            UpdateModeButton();
            Layout();
            try { Directory.CreateDirectory(preferences); AtomicFile.WriteText(path, mode.ToString()); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            { SetStatus(Ui.Text("Режим панели изменён только для этого сеанса."), error: true); }
        };
        sidebarLanguage.Add(UpdateModeButton);
        UpdateModeButton();
        projectMenu.Opened += (_, _) => Layout();
        projectMenu.Closed += (_, _) => Layout();
        rail.PointerEntered += (_, _) => Layout();
        rail.PointerExited += (_, _) => Layout();
        Layout();
    }

    private PathIcon Mark()
    {
        var mark = new PathIcon { Width = 32, Height = 32 };
        Paint(mark, PathIcon.DataProperty, "StudioMark");
        Paint(mark, PathIcon.ForegroundProperty, "AccentInk");
        return mark;
    }

    private static PathIcon Glyph(string geometry) => new() { Data = StreamGeometry.Parse(geometry), Width = 17, Height = 17 };

    private Func<Task> SetupTool(Button button, Func<string> name, string icon, Action click)
    {
        button.Content = Glyph(icon);
        button.Classes.Add("footerTool");
        button.Width = button.Height = 44;
        button.Padding = new Thickness(0);
        button.HorizontalContentAlignment = HorizontalAlignment.Center;
        button.VerticalContentAlignment = VerticalAlignment.Center;
        sidebarLanguage.Add(() =>
        {
            Avalonia.Automation.AutomationProperties.SetName(button, name());
            ToolTip.SetTip(button, name());
        });
        Task Activate() => button.IsEnabled ? RunNavigation(() => { click(); return Task.CompletedTask; }) : Task.CompletedTask;
        button.Click += async (_, _) => await Activate();
        return Activate;
    }

    private void SetupNav(Button button, Func<string> name, string icon, Func<Task> go)
    {
        sidebarLanguage.Add(() =>
        {
            var label = Label(name());
            label.IsVisible = !sidebarCompact;
            button.Content = Row(Glyph(icon), label);
            ToolTip.SetTip(button, name());
            Avalonia.Automation.AutomationProperties.SetName(button, name());
        });
        button.HorizontalAlignment = HorizontalAlignment.Stretch;
        button.HorizontalContentAlignment = HorizontalAlignment.Left;
        button.Padding = new Thickness(14, 11);
        button.Click += async (_, _) => await RunNavigation(go);
    }

    // Store destinations only. Never retain old editors, decrypted fields or drafts.
    private readonly Button historyBack = SecretIcon("M20 11H7.8L13.4 5.4L12 4L4 12L12 20L13.4 18.6L7.8 13H20Z", "");
    private readonly record struct Destination(Button Section, Guid? Entry, Guid? Tab, string? Node);
    private readonly List<Destination> navigation = [];
    private int position = -1;
    private Action<SecretTitle?>? displayEntry;
    private System.Action? cardBack;
    private System.Action? returnToCard
    {
        get => cardBack;
        set { cardBack = value; UpdateHistoryButtons(); }
    }
    private Action<string?>? restoreNode;
    private bool replaying;
    private bool Available(Destination item) => item.Tab == null || configurationTabs.Any(t => t.Id == item.Tab);
    private void UpdateHistoryButtons()
    {
        historyBack.IsEnabled = cardBack != null || navigation.Take(position).Any(Available);
    }

    private void ClearPageState()
    {
        displayEntry = null;
        refreshSecretList = null;
        projectListSearch = null;
        agentSearch = null;
        returnToCard = null;
    }

    private void ResetNavigation(bool keepPage = false)
    {
        navigation.Clear();
        position = -1;
        if (!keepPage) ClearPageState();
        else UpdateHistoryButtons();
    }

    private void RememberPage(Guid? entry = null, Guid? tabId = null, string? node = null)
    {
        if (section == null || replaying) return;
        var destination = new Destination(section, entry, tabId, node);
        if (position >= 0 && navigation[position] == destination) return;
        navigation.RemoveRange(position + 1, navigation.Count - position - 1);
        navigation.Add(destination);
        if (navigation.Count > 100) navigation.RemoveAt(0);
        position = navigation.Count - 1;
        UpdateHistoryButtons();
    }

    private void WatchMouseNavigation()
    {
        AddHandler(KeyDownEvent, async (_, e) =>
        {
            int step = (e.KeyModifiers, e.Key) switch
            {
                (KeyModifiers.Alt, Key.Left) when !OperatingSystem.IsMacOS() => -1,
                (KeyModifiers.Alt, Key.Right) when !OperatingSystem.IsMacOS() => 1,
                (KeyModifiers.Meta, Key.OemOpenBrackets) when OperatingSystem.IsMacOS() => -1,
                (KeyModifiers.Meta, Key.OemCloseBrackets) when OperatingSystem.IsMacOS() => 1,
                _ => 0
            };
            if (step == 0) return;
            e.Handled = true;
            await MoveThroughHistory(step);
        }, Avalonia.Interactivity.RoutingStrategies.Tunnel);
        AddHandler(PointerPressedEvent, async (_, e) =>
        {
            var button = e.GetCurrentPoint(this).Properties.PointerUpdateKind;
            if (button is not (Avalonia.Input.PointerUpdateKind.XButton1Pressed or Avalonia.Input.PointerUpdateKind.XButton2Pressed)) return;
            e.Handled = true;
            await MoveThroughHistory(button == Avalonia.Input.PointerUpdateKind.XButton1Pressed ? -1 : 1);
        }, Avalonia.Interactivity.RoutingStrategies.Tunnel, true);
    }

    private Task MoveThroughHistory(int step)
    {
        if (busy || pendingSystemLock || pinDialog != null) return Task.CompletedTask;
        if (step < 0 && returnToCard is { } back)
            return RunNavigation(() => { back(); return Task.CompletedTask; });

        int next = position + step;
        SecretTitle? target = null;
        while (next >= 0 && next < navigation.Count)
        {
            if (!Available(navigation[next])) { next += step; continue; }
            if (navigation[next].Entry is not Guid id) break;
            if (manager.IsOpen && (target = manager.AllTitles.FirstOrDefault(t => t.Id == id)) != null) break;
            next += step;
        }
        if (next < 0 || next >= navigation.Count) return Task.CompletedTask;
        return RunNavigation(async () =>
        {
            var destination = navigation[next];
            position = next;
            replaying = true;
            try
            {
                await Visit();
            }
            finally
            {
                replaying = false;
                UpdateHistoryButtons();
            }

            async Task Visit()
            {
                if (destination.Section == secretsNav && manager.IsOpen)
                {
                    if (section == secretsNav && displayEntry != null) displayEntry(target);
                    else
                    {
                        ClearDocument();
                        SelectSection(secretsNav);
                        PersonalSecrets(target);
                    }
                }
                else if (destination.Section == homeNav) Home();
                else if (destination.Section == settingsNav) Settings();
                else if (destination.Section == sopsNav)
                {
                    if (section != sopsNav || activeTab?.Id != destination.Tab || restoreNode == null || returnToCard != null)
                    {
                        activeTab = configurationTabs.First(t => t.Id == destination.Tab);
                        await ConfigurationTool();
                    }
                    restoreNode?.Invoke(destination.Node);
                }
                else if (destination.Section == agentNav) await AgentTool();
                else if (destination.Section == base64Nav) ShowBase64();
                else if (destination.Section == projectPicker) ProjectList();
                else await EnterSection(destination.Section);
            }
        });
    }

    private IDisposable? selectedFill;
    private void SelectSection(Button active)
    {
        selectedFill?.Dispose();
        if (section != active) showEditorMenu = active == sopsNav;
        section = active;
        RefreshEditorMenu();
        foreach (var button in new[] { homeNav, sopsNav, secretsNav, agentNav, base64Nav, settingsNav })
        {
            button.Background = Brushes.Transparent;
            button.FontWeight = button == active ? FontWeight.SemiBold : FontWeight.Normal;
        }
        if (active == projectPicker) return;
        selectedFill = active.Bind(Button.BackgroundProperty, this.GetResourceObservable("Tint"));
    }

    private Task EnterSection(Button active)
    {
        ClearDocument();
        SelectSection(active);
        Container();
        return Task.CompletedTask;
    }

    private void Card(params Control[] controls) => body.Children.Add(CardContent(controls));

    private Border CardContent(params Control[] controls)
    {
        var stack = new StackPanel { Spacing = 12 };
        foreach (var control in controls) stack.Children.Add(control);
        var card = new Border { Padding = new Thickness(24), CornerRadius = new CornerRadius(12),
            BorderThickness = new Thickness(1), Child = stack };
        Paint(card, Border.BackgroundProperty, "Surface"); Paint(card, Border.BorderBrushProperty, "Line");
        return card;
    }

    private void ClearDocument()
    {
        hasChanges = null;
        resetConfiguration?.Invoke();
        resetConfiguration = null;
        CloseEditorDrawer();
        editorIcons.Children.Clear();
        editorCommands.Children.Clear();
        editorDropdownOpen = false;
        editorCommands.IsEnabled = true;
    }

    private void LimitPageWidth(double maxWidth = 840)
    {
        var layout = new Grid { Margin = body.Margin };
        layout.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Star) { MaxWidth = maxWidth });
        body.Margin = new Thickness(0);
        work.Content = layout;
        layout.Children.Add(body);
    }

    private void Home()
    {
        ClearDocument(); SelectSection(homeNav); Page(Ui.Text("Добро пожаловать в Skopka Studio"));
        LimitPageWidth();
        var project = manager.CurrentProject;
        if (project != null)
        {
            body.Children.Add(Pair(ColorDot(project.Color), Label(project.Name, 22), "Auto,*"));
            if (project.Description.Length > 0) body.Children.Add(Label(project.Description));
            body.Children.Add(Label(ProjectSummary(project)));
        }
        else body.Children.Add(Label(Ui.Text("Инструменты разработчика"), 17));
        Card(Row(Glyph(JsonIcon), Label(Ui.Text("Конфигурация"), 21)), Label(Ui.Text("Открывайте файлы или вставляйте JSON, JSON5, YAML, .env и INI. Для шифрования включите SOPS.")),
            Action(Ui.Text("Открыть конфигурацию"), ConfigurationTool));
        Card(Row(Glyph(SecretsIcon), Label(Ui.Text("Мои секреты"), 21)), Label(Ui.Text("Находите рабочие пароли и токены по проекту или названию.")),
            Action(Ui.Text("Перейти к записям"), () => EnterSection(secretsNav)));
        Card(Row(Glyph(AgentIcon), Label(Ui.Text("SSH-агент"), 21)), Label(Ui.Text("Сопоставляйте ключи OpenSSH с записями Studio.")),
            Action(Ui.Text("Открыть агент"), AgentTool));
        Card(Row(Glyph(Base64Icon), Label("Base64", 21)),
            Label(Ui.Text("Кодируйте текст в Base64 или Base64URL и декодируйте оба формата.")),
            Action(Ui.Text("Открыть Base64"), Base64Tool));
    }

    private static Grid SettingRow(string name, Control action, string? description = null) =>
        SettingRowContent(name, action, description == null ? null : Label(description, 14));

    private static Grid SettingRowContent(string name, Control action, Control? description)
    {
        var row = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 20 };
        var labels = new StackPanel { Spacing = 4, VerticalAlignment = VerticalAlignment.Center };
        labels.Children.Add(Label(name));
        if (description != null) labels.Children.Add(description);
        action.HorizontalAlignment = HorizontalAlignment.Right;
        action.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(action, 1);
        row.Children.Add(labels);
        row.Children.Add(action);
        return row;
    }

    private ToggleSwitch ConfirmedSwitch(string name, bool current, Func<Task> configure)
    {
        var toggle = new ToggleSwitch { IsChecked = current,
            OnContent = Ui.Text("Вкл."), OffContent = Ui.Text("Выкл.") };
        Avalonia.Automation.AutomationProperties.SetName(toggle, name);
        toggle.IsCheckedChanged += async (_, _) =>
        {
            if (toggle.IsChecked == current) return;
            toggle.IsChecked = current;
            await RunAction(configure);
        };
        return toggle;
    }

    private void Settings()
    {
        ClearDocument();
        SelectSection(settingsNav);
        Page(Ui.Text("Настройки"));
        LimitPageWidth();
        var theme = new ToggleSwitch { OnContent = Ui.Text("Тёмная"), OffContent = Ui.Text("Светлая"),
            IsChecked = RequestedThemeVariant == ThemeVariant.Dark };
        Avalonia.Automation.AutomationProperties.SetName(theme, Ui.Text("Тема оформления"));
        theme.IsCheckedChanged += (_, _) =>
        {
            bool selected = theme.IsChecked == true;
            RequestedThemeVariant = selected ? ThemeVariant.Dark : ThemeVariant.Light;
            try
            {
                Directory.CreateDirectory(preferences);
                AtomicFile.WriteText(Path.Combine(preferences, "theme.txt"), selected ? "dark" : "light");
            }
            catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
            { SetStatus(Ui.Text("Тема применена для этого сеанса."), error: true); }
        };
        var language = new ComboBox { ItemsSource = new[] { "Русский", "English" }, SelectedIndex = Ui.English ? 1 : 0 };
        Avalonia.Automation.AutomationProperties.SetName(language, Ui.Text("Язык"));
        language.SelectionChanged += (_, _) =>
        {
            Ui.English = language.SelectedIndex == 1;
            foreach (var refresh in sidebarLanguage) refresh();
            Settings();
            try
            {
                Directory.CreateDirectory(preferences);
                AtomicFile.WriteText(Path.Combine(preferences, "language.txt"), Ui.English ? "en" : "ru");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            { SetStatus(Ui.Text("Язык изменён только для этого сеанса."), error: true); }
        };
        var wrap = new ToggleSwitch { IsChecked = wrapLines, OnContent = Ui.Text("Вкл."), OffContent = Ui.Text("Выкл.") };
        Avalonia.Automation.AutomationProperties.SetName(wrap, Ui.Text("Переносить строки"));
        wrap.IsCheckedChanged += (_, _) =>
        {
            wrapLines = wrap.IsChecked == true;
            try
            {
                Directory.CreateDirectory(preferences);
                AtomicFile.WriteText(WrapPreference, wrapLines ? "1" : "0");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            { SetStatus(Ui.Text("Перенос строк изменён только для этого сеанса."), error: true); }
        };
        Card(Label(Ui.Text("Общие"), 19), SettingRow(Ui.Text("Тема"), theme), SettingRow(Ui.Text("Язык"), language),
            UnlockPromptSetting(startup: true), TraySetting());
        var startup = new ComboBox
        {
            ItemsSource = new[] { Ui.Text("Пустую вкладку"), Ui.Text("Ранее открытые файлы") },
            SelectedIndex = restoreTabs ? 1 : 0, MinWidth = 210
        };
        Avalonia.Automation.AutomationProperties.SetName(startup, Ui.Text("При запуске открывать"));
        startup.SelectionChanged += (_, _) =>
        {
            if (startup.SelectedIndex < 0) return;
            restoreTabs = startup.SelectedIndex == 1;
            try
            {
                Directory.CreateDirectory(preferences);
                AtomicFile.WriteText(RestoreTabsPreference, restoreTabs ? "1" : "0");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            { SetStatus(Ui.Text("Настройка открытия вкладок изменена только для этого сеанса."), error: true); }
        };
        Card(Label(Ui.Text("Конфигурация"), 19),
            SettingRow(Ui.Text("При запуске открывать"), startup, Ui.Text("У каждого пространства свой список вкладок.")),
            SettingRow(Ui.Text("Переносить строки"), wrap));
        var title = Label(Ui.Text("Безопасность"), 19);
        var pinControls = new StackPanel { Spacing = 10 };
        bool hasPin = manager.HasPin;
        var pin = ConfirmedSwitch(Ui.Text("PIN приложения"), hasPin, () =>
        {
            if (!hasPin) return SetupPin(false);
            return DisablePin();
        });
        pinControls.Children.Add(SettingRow(Ui.Text("PIN приложения"), hasPin
            ? Row(Action(Ui.Text("Изменить PIN"), () => SetupPin(true)), pin) : pin));
        AddHelloControl(pinControls);
        var divider = new Border { Height = 1, Margin = new Thickness(0, 3) };
        Paint(divider, Border.BackgroundProperty, "Line");
        Control unlock;
        var password = SettingRow(Ui.Text("Мастер-пароль контейнера"), Action(Ui.Text("Изменить мастер-пароль"), ChangeMasterPassword));
        password.IsVisible = manager.Exists;
        var option = Ui.Text("Использовать PIN для разблокировки");
        if (!manager.CanConfigureSecrets)
        {
            bool exists = manager.Exists;
            bool? known = manager.KnownSecretPinSetting;
            var locked = ConfirmedSwitch(option, known == true, () => exists ? ConfigureSecretPin(known != true) : CreateContainer(false));
            if (!exists || known == null) locked.OffContent = locked.OnContent = exists ? Ui.Text("Закрыто") : Ui.Text("Нет контейнера");
            locked.IsEnabled = !exists || hasPin;
            unlock = SettingRow(option, locked, exists
                ? (hasPin ? Ui.Text("Для изменения настройки введите мастер-пароль.") : Ui.Text("Сначала настройте PIN Studio."))
                : Ui.Text("Сначала создайте контейнер секретов."));
        }
        else
        {
            bool enabled = manager.UsePinForSecrets;
            var toggle = ConfirmedSwitch(option, enabled, () =>
            {
                if (!enabled) return ConfigureSecretPin(true);
                manager.SetUsePinForSecrets(false);
                Settings();
                return Task.CompletedTask;
            });
            toggle.IsEnabled = hasPin;
            unlock = SettingRow(option, toggle, manager.HasPin
                ? Ui.Text("Первый раз за сеанс введите мастер-пароль. Затем контейнер можно открывать по PIN.")
                : Ui.Text("Сначала настройте PIN Studio."));
        }
        Card(title, pinControls, divider, password, IdleSetting(), unlock, UnlockPromptSetting(), LocalApiSetting());
        Card(Label(Ui.Text("Перенос хранилища"), 19), TransferButtons());
        AboutCard();
    }

    private string SectionTitle() => section == projectPicker ? Ui.Text("Проекты")
        : section == base64Nav ? "Base64" : section == agentNav ? Ui.Text("SSH-агент") : section == secretsNav ? Ui.Text("Мои секреты") : Ui.Text("Конфигурация");

    private void Container()
    {
        if (section == sopsNav) { _ = ConfigurationTool(); return; }
        if (section == projectPicker)
        {
            ProjectList();
            return;
        }
        if (manager.IsOpen)
        {
            PersonalSecrets();
            return;
        }
        Page(SectionTitle());
        LimitPageWidth();
        bool exists = manager.Exists;
        var open = Action(exists ? Ui.Text("Разблокировать") : Ui.Text("Создать контейнер"), async () =>
        {
            if (manager.ScreenLocked) await UnlockWithPin();
            else if (exists) await OpenContainer();
            else await CreateContainer(false);
        }, "accent");
        var buttons = Row(open);
        if (exists) buttons.Children.Add(Action(Ui.Text("Сбросить"), () => CreateContainer(true), "danger"));
        var icon = Glyph(LockIcon);
        icon.Width = icon.Height = 26;
        Paint(icon, PathIcon.ForegroundProperty, "AccentInk");
        var heading = Label(Ui.Text("Общий контейнер Skopka Studio"), 24);
        heading.FontWeight = FontWeight.SemiBold;
        heading.TextAlignment = TextAlignment.Center;
        var description = Label(exists ? Ui.Text("Секреты заблокированы")
            : Ui.Text("Создайте общий зашифрованный контейнер для секретов и ключей age всех проектов."));
        description.TextAlignment = TextAlignment.Center;
        description.MaxWidth = 500;
        buttons.HorizontalAlignment = HorizontalAlignment.Center;
        Card(icon, heading, description, buttons);
    }

    private Task OpenContainer() => OpenContainer(null);

    private async Task OpenContainer(string? dialogTitle, Window? owner = null)
    {
        unlockRequested = false;
        var opened = await ConfirmCredential(dialogTitle ?? Ui.Text("Открыть контейнер"), Ui.Text("Мастер-пароль контейнера"),
            Ui.Text("Открыть"), MasterInput(), manager.Unlock, owner: owner, unlockVault: true);
        if (opened && !pendingSystemLock) AfterAuthentication();
        else SetStatus("");
    }

    private async Task CreateContainer(bool replace)
    {
        if (!await ConfirmProtection()) { SetStatus(""); return; }
        var repeat = MasterInput();
        var repeatLabel = Ui.Text("Повторите пароль");
        Avalonia.Automation.AutomationProperties.SetName(repeat, repeatLabel);
        var fields = new List<Control> { Label(repeatLabel), repeat };
        var consent = new CheckBox { Content = Ui.Text("Заменить существующий контейнер пустым") };
        if (replace) fields.Add(consent);
        try
        {
            var created = await ConfirmCredential(
                replace ? Ui.Text("Перезапись контейнера") : Ui.Text("Создать общий контейнер"),
                Ui.Text("Придумайте пароль (минимум 12 символов)"),
                replace ? Ui.Text("Перезаписать контейнер") : Ui.Text("Создать"),
                MasterInput(), password =>
                {
                    if (password != repeat.Text) throw new InvalidOperationException(Ui.Text("Пароли должны совпадать."));
                    if (replace && consent.IsChecked != true) throw new InvalidOperationException(Ui.Text("Подтвердите перезапись."));
                    if (recovery.Count != 0) throw new InvalidOperationException(Ui.Text("Сначала разблокируйте хранилище и сохраните черновики."));
                    if (replace && manager.ScreenLocked)
                    {
                        if (password.Length < 12) throw new InvalidOperationException(Ui.Text("Нужно минимум 12 символов."));
                        manager.Lock();
                    }
                    manager.Create(password, replace);
                }, replace ? Ui.Text("Все секреты и ключи age будут удалены. Проекты и пути в projects.json сохранятся. Если старый контейнер ещё не открывали в этой версии, сначала откройте его для переноса проектов.") : null,
                destructive: replace, fields: fields, confirmation: replace ? consent : null);
            if (created && !pendingSystemLock) AfterAuthentication();
            else SetStatus("");
        }
        finally { repeat.Text = ""; }
    }
}
