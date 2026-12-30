using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.VisualTree;
using Avalonia.Input;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Themes.Fluent;
using Avalonia.Threading;
using Skopka.Studio;

public sealed class WindowsLockCheck : Application
{
    public override void Initialize() => Styles.Add(new FluentTheme());

    public override void OnFrameworkInitializationCompleted()
    {
        var desktop = (IClassicDesktopStyleApplicationLifetime)ApplicationLifetime!;
        var directory = Directory.CreateTempSubdirectory("skopka-lock-");
        var manager = new SecretManager(Path.Combine(directory.FullName, "vault.bin"));
        manager.EnablePin("012345");
        var keyPath = "";
        var agent = new TestAgent();
        var window = new StudioWindow(manager, directory.FullName, () => Task.FromResult(false))
        {
            ShowInTaskbar = false,
            Agent = agent,
            KeyFilePicker = (_, _) => Task.FromResult(keyPath)
        };
        desktop.MainWindow = window;
        bool started = false;
        window.Opened += (_, _) => Dispatcher.UIThread.Post(async () =>
        {
            if (started) return;
            started = true;
            try
            {
                if (desktop.Args?.Contains("--otp") == true)
                {
                    await OtpTests.Check(window, manager, directory.FullName);
                    return;
                }
                if (desktop.Args?.Contains("--windows-help") == true)
                {
                    await CheckHelp(desktop, window);
                    return;
                }
                if (desktop.Args?.Contains("--windows-tray") == true)
                {
                    await CheckTray(directory.FullName);
                    return;
                }
                if (desktop.Args?.Contains("--unlock-return") == true)
                {
                    await CheckUnlockReturn(desktop, window, manager, directory.FullName);
                    return;
                }
                if (desktop.Args?.Contains("--windows-powershell") == true || desktop.Args?.Contains("--local-api") == true)
                {
                    await LocalApiTests.Check(desktop, window, manager, directory.FullName);
                    return;
                }
                if (desktop.Args?.Contains("--windows-updates") == true)
                {
                    await UpdateWindowTests.Check(desktop, directory.FullName);
                    return;
                }
                if (desktop.Args?.Contains("--windows-folders") == true)
                {
                    await FolderWindowTests.Check(desktop, window, manager, directory.FullName);
                    return;
                }
                var sizeDir = Directory.CreateDirectory(Path.Combine(directory.FullName, "window-size")).FullName;
                StudioWindow TestWindow() => new(new SecretManager(Path.Combine(sizeDir, "vault.bin")), sizeDir)
                    { ShowInTaskbar = false };
                var sized = TestWindow();
                sized.Show();
                sized.Width = 1030; sized.Height = 630;
                await Task.Delay(150);
                sized.Close();
                var reopened = TestWindow();
                reopened.Show(); await Task.Delay(150);
                if (Math.Abs(reopened.Bounds.Width - 1030) > 2 || Math.Abs(reopened.Bounds.Height - 630) > 2)
                    throw new Exception($"Window dimensions not restored: {reopened.Bounds}");
                reopened.WindowState = WindowState.Maximized; await Task.Delay(180);
                reopened.Close();
                var maximized = TestWindow();
                maximized.Show(); await Task.Delay(150);
                if (maximized.WindowState != WindowState.Maximized) throw new Exception("Maximized state lost");
                maximized.WindowState = WindowState.Normal; await Task.Delay(180);
                if (Math.Abs(maximized.Bounds.Width - 1030) > 2 || Math.Abs(maximized.Bounds.Height - 630) > 2)
                    throw new Exception($"Normal bounds lost: {maximized.Bounds}");
                maximized.Close();
                var firstPath = Path.Combine(sizeDir, "first.json");
                var otherPath = Path.Combine(sizeDir, "other.ini");
                File.WriteAllText(firstPath, "{}");
                File.WriteAllText(otherPath, "[db]\nname=demo");
                var tabsPath = Path.Combine(sizeDir, "configuration-tabs.json");
                File.WriteAllText(tabsPath, System.Text.Json.JsonSerializer.Serialize(new {
                    Files = new[] { firstPath, firstPath, otherPath, Path.Combine(sizeDir, "missing.ini") }, Active = otherPath }));
                var restored = TestWindow();
                restored.Show();
                restored.GetVisualDescendants().OfType<Button>().Single(b =>
                    Avalonia.Automation.AutomationProperties.GetName(b) == "Конфигурация")
                    .RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
                await Task.Delay(480);
                if (restored.GetVisualDescendants().OfType<TextBox>().Single(b =>
                        Avalonia.Automation.AutomationProperties.GetName(b) == "JSON").Text != File.ReadAllText(otherPath) ||
                    restored.GetVisualDescendants().OfType<Button>().Count(b =>
                        Avalonia.Automation.AutomationProperties.GetName(b)?.StartsWith("Закрыть вкладку · ") == true) != 2 ||
                    File.ReadAllText(tabsPath).Contains("demo")) throw new Exception("File session restore");
                restored.Close();
                Guid projectId;
                using (var scoped = new SecretManager(Path.Combine(sizeDir, "vault.bin")))
                {
                    projectId = scoped.SaveProject(new StudioProject(Guid.Empty, "Scoped")).Id;
                    scoped.SelectProject(projectId);
                }
                var projectTabPath = Path.Combine(sizeDir, $"configuration-tabs-{projectId:N}.json");
                File.WriteAllText(projectTabPath, System.Text.Json.JsonSerializer.Serialize(new { Files = new[] { firstPath }, Active = firstPath }));
                var scopedWindow = TestWindow();
                T ScopedControl<T>(string name) where T : Control => scopedWindow.GetVisualDescendants().OfType<T>().Single(c =>
                    Avalonia.Automation.AutomationProperties.GetName(c) == name);
                async Task GoScoped(string name)
                {
                    ScopedControl<Button>(name).RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
                    await Task.Delay(350);
                }
                async Task PickScope(string name)
                {
                    var choices = (MenuFlyout)ScopedControl<Button>("Выбор проекта").Flyout!;
                    choices.Items.OfType<MenuItem>().Single(m => Avalonia.Automation.AutomationProperties.GetName(m) == name)
                        .RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(MenuItem.ClickEvent));
                    await Task.Delay(380);
                }
                scopedWindow.Show(); await Task.Delay(150);
                await GoScoped("Конфигурация");
                if (ScopedControl<TextBox>("JSON").Text != "{}") throw new Exception("Restored wrong project");
                await GoScoped("Новая вкладка");
                if (!ScopedControl<Button>("Без имени 1").IsEffectivelyVisible) throw new Exception("Restored file consumed a tab number");
                ScopedControl<TextBox>("JSON").Text = "draft"; await Task.Delay(250);
                await PickScope("Все проекты");
                if (ScopedControl<TextBox>("JSON").Text != File.ReadAllText(otherPath)) throw new Exception("Global tabs lost");
                await PickScope("Без проекта");
                if (!string.IsNullOrEmpty(ScopedControl<TextBox>("JSON").Text)) throw new Exception("Unassigned tabs leaked");
                await PickScope("Scoped");
                if (ScopedControl<TextBox>("JSON").Text != "draft" || File.ReadAllText(projectTabPath).Contains("draft"))
                    throw new Exception("Project draft lost or persisted");
                ScopedControl<TextBox>("JSON").Text = ""; await Task.Delay(200);
                await GoScoped("Настройки");
                var startup = ScopedControl<ComboBox>("При запуске открывать");
                if (startup.SelectedIndex != 1) throw new Exception("Wrong default tab setting");
                startup.SelectedIndex = 0;
                await GoScoped("Конфигурация");
                if (!ScopedControl<Button>("first.json").IsEffectivelyVisible) throw new Exception("Changing startup closed open file");
                scopedWindow.Close();
                scopedWindow = TestWindow(); scopedWindow.Show(); await Task.Delay(150);
                await GoScoped("Конфигурация");
                if (!string.IsNullOrEmpty(ScopedControl<TextBox>("JSON").Text) || !ScopedControl<Button>("Без имени 1").IsEffectivelyVisible)
                    throw new Exception("Blank startup ignored");
                scopedWindow.Close();
                var draftVault = Path.Combine(sizeDir, "vault.bin");
                File.WriteAllText(Path.Combine(sizeDir, "prompt-on-startup.txt"), "0");
                var drafts = new SecretManager(draftVault);
                drafts.Create("disposable test password");
                scopedWindow = new StudioWindow(drafts, sizeDir) { ShowInTaskbar = false };
                scopedWindow.Show(); await Task.Delay(150);
                await GoScoped("Конфигурация");
                var draftSource = ScopedControl<TextBox>("JSON");
                draftSource.Text = """{"environment":"sandbox","items":[1,2]}""";
                await Task.Delay(400);
                ScopedControl<CheckBox>("Поиск по пути").IsChecked = true;
                ScopedControl<TextBox>("Поиск").Text = "environment"; await Task.Delay(180);
                if (ScopedControl<TextBox>("Значение JSON").Text != "sandbox") throw new Exception("String delimiters");
                await GoScoped("Изменить значение");
                ScopedControl<TextBox>("Значение JSON").Text = "pending-secret-19";
                ScopedControl<TextBox>("Значение JSON").CaretIndex = 5;
                await Task.Delay(100);
                foreach (var unavailable in new[] { draftVault, projectTabPath })
                {
                    using (File.Open(unavailable, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
                    {
                        if (unavailable == draftVault) scopedWindow.OnComputerLocked();
                        else
                        {
                            var release = new TaskCompletionSource();
                            var run = typeof(StudioWindow).GetMethod("RunAction",
                                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
                            var inFlight = (Task)run.Invoke(scopedWindow, [new Func<Task>(() => release.Task)])!;
                            scopedWindow.OnComputerLocked();
                            if (((Control)scopedWindow.Content!).IsVisible) throw new Exception("Deferred lock left shell visible");
                            release.SetResult();
                            await inFlight;
                        }
                        await Task.Delay(250);
                        if (drafts.IsOpen || scopedWindow.GetVisualDescendants().OfType<TextBox>().Any(b =>
                            b.Text?.Contains("pending-secret-19") == true || b.Text?.Contains("sandbox") == true))
                            throw new Exception("Draft exposed on lock write failure");
                    }
                    drafts.Unlock("disposable test password");
                    await GoScoped("Конфигурация");
                    if (ScopedControl<TextBox>("Значение JSON").Text != "pending-secret-19")
                        throw new Exception("Draft lost on lock write failure");
                }
                Console.WriteLine("PASS: lock during vault and tab preference write failures");
                scopedWindow.Close(); await Task.Delay(200);
                if (scopedWindow.IsVisible || File.ReadAllText(draftVault).Contains("pending-secret-19") ||
                    File.ReadAllText(projectTabPath).Contains("pending-secret-19") || File.ReadAllText(projectTabPath).Contains("sandbox"))
                    throw new Exception("Draft not protected");
                scopedWindow = TestWindow(); scopedWindow.Show(); await Task.Delay(120);
                await GoScoped("Конфигурация");
                if (scopedWindow.GetVisualDescendants().OfType<TextBox>().Any(b => b.Text?.Contains("pending-secret-19") == true))
                    throw new Exception("Draft visible before unlock");
                scopedWindow.GetVisualDescendants().OfType<Button>().Single(b => Equals(b.Content, "Разблокировать"))
                    .RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
                await Task.Delay(150);
                var draftDialog = desktop.Windows.Single(w => w.Owner == scopedWindow);
                draftDialog.GetVisualDescendants().OfType<TextBox>().Single().Text = "disposable test password";
                draftDialog.GetVisualDescendants().OfType<Button>().Single(b => Equals(b.Content, "Открыть"))
                    .RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
                await Task.Delay(850);
                if (ScopedControl<TextBox>("Значение JSON").Text != "pending-secret-19" ||
                    ScopedControl<TextBox>("Значение JSON").CaretIndex != 5) throw new Exception("Inline draft recovery");
                ScopedControl<TextBox>("Значение JSON").Focus();
                ScopedControl<Button>("Закрыть карточку").Focus();
                await Task.Delay(450);
                if (!ScopedControl<TextBox>("JSON").Text!.Contains("\"pending-secret-19\"")) throw new Exception("Restored edit apply");
                scopedWindow.Close(); await Task.Delay(150);
                scopedWindow = TestWindow(); scopedWindow.Show(); await Task.Delay(150);
                await GoScoped("Конфигурация");
                await GoScoped("Новая вкладка");
                ScopedControl<TextBox>("JSON").Text = "second-draft-30"; await Task.Delay(200);
                scopedWindow.Close(); await Task.Delay(180);
                var exitDialog = desktop.Windows.Single(w => w.Owner == scopedWindow);
                exitDialog.GetVisualDescendants().OfType<Button>().Single(b => Equals(b.Content, "Сохранить черновики"))
                    .RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
                await Task.Delay(200);
                var saveDialog = desktop.Windows.Single(w => w.Owner == scopedWindow);
                saveDialog.GetVisualDescendants().OfType<TextBox>().Single().Text = "disposable test password";
                saveDialog.GetVisualDescendants().OfType<Button>().Single(b => Equals(b.Content, "Сохранить"))
                    .RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
                await Task.Delay(750);
                if (scopedWindow.IsVisible || File.ReadAllText(draftVault).Contains("second-draft-30") ||
                    File.ReadAllText(projectTabPath).Contains("second-draft-30")) throw new Exception("Save at exit");
                Console.WriteLine("PASS: encrypted restart, locked exit, pending field and editor position");
                Console.WriteLine("PASS: per-workspace file restore, isolated drafts and blank startup");
                Console.WriteLine("PASS: restore file tabs and active file, skip missing and duplicates");
                Console.WriteLine("PASS: restore normal size and maximized state");
                var mark = window.GetVisualDescendants().OfType<PathIcon>().Single(icon => icon.Width == 32);
                foreach (var (theme, color) in new[] { (ThemeVariant.Light, "#11654E"), (ThemeVariant.Dark, "#80DFBF") })
                {
                    window.RequestedThemeVariant = theme;
                    if (mark.Data == null || mark.Foreground is not ISolidColorBrush brush ||
                        brush.Color != Color.Parse(color) || window.Icon == null)
                        throw new Exception("Application branding did not follow theme");
                }
                Console.WriteLine("PASS: light and dark brand mark, window icon");
                Button FooterTool(string name) => window.GetVisualDescendants().OfType<Button>().Single(b =>
                    Avalonia.Automation.AutomationProperties.GetName(b) == name && b.Content is PathIcon);
                var settings = FooterTool("Настройки");
                var quick = FooterTool("Заблокировать секреты");
                var full = FooterTool("Полностью заблокировать");
                settings.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
                if (!window.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text == "Безопасность"))
                    throw new Exception("Settings tool did not navigate");
                var link = window.GetVisualDescendants().OfType<HyperlinkButton>().Single(b => b.NavigateUri?.Host == "skopka.ru");
                if (link.NavigateUri?.AbsoluteUri != "https://skopka.ru/") throw new Exception("Invalid portfolio link");
                Window Active() => desktop.Windows.LastOrDefault(w => w.Owner == window) ?? window;
                void Preview(string name)
                {
                    if (Environment.GetEnvironmentVariable("STUDIO_TEST_PREVIEW") != "1") return;
                    var visual = (Control)Active().Content!;
                    using var bitmap = new Avalonia.Media.Imaging.RenderTargetBitmap(PixelSize.FromSize(visual.Bounds.Size, 1));
                    bitmap.Render(visual);
                    bitmap.Save(Path.Combine(AppContext.BaseDirectory, name + ".png"));
                }
                Button Named(string name) => Active().GetVisualDescendants().OfType<Button>().Single(b => Equals(b.Content, name));
                void Click(string name) => Named(name).RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
                ToggleSwitch Switch(string name) => window.GetVisualDescendants().OfType<ToggleSwitch>().Single(t =>
                    Avalonia.Automation.AutomationProperties.GetName(t) == name);
                Button Nav(string name) => window.GetVisualDescendants().OfType<Button>().Single(b =>
                    Avalonia.Automation.AutomationProperties.GetName(b) == name);
                void Navigate(string name) => Nav(name).RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
                async Task Idle() => await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
                var help = FooterTool("Справка");
                if (help.TranslatePoint(default, window)!.Value.X <= settings.TranslatePoint(default, window)!.Value.X)
                    throw new Exception("Help should follow Settings");
                Navigate("Справка"); await Idle();
                var shortcuts = Active().GetVisualDescendants().OfType<TextBlock>().Select(t => t.Text).ToHashSet();
                if (Active().Title != "Справка" || !new[] { "Ctrl+C", "Ctrl+Shift+C", "Ctrl+F", "Ctrl+N", "Ctrl+E",
                    "Ctrl+S", "Ctrl+G", "Ctrl+U", "Ctrl+L", "Ctrl+Shift+L", "Esc", "Ctrl+D" }.All(shortcuts.Contains))
                    throw new Exception("Missing shortcuts in help");
                Click("Закрыть"); await Idle();
                window.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.F1 });
                await Idle();
                if (Active().Title != "Справка") throw new Exception("F1 did not open help");
                Click("Закрыть"); await Idle();
                if (Active() != window || !settings.IsEffectivelyEnabled) throw new Exception("Help did not return to Settings");
                using var releases = new HttpClient(new ReleaseStub(200, "v99.10.0"));
                using var failedCheck = new HttpClient(new ReleaseStub(500, ""));
                window.UpdateClient = failedCheck;
                Click("Проверить обновления"); await Idle();
                var checkMessage = window.GetVisualDescendants().OfType<TextBlock>()
                    .Single(t => t.Text == "Не удалось проверить обновления. Попробуйте позже.");
                if (!checkMessage.Classes.Contains("error")) throw new Exception("Missing update error style");
                window.UpdateClient = releases;
                Click("Проверить обновления"); await Idle();
                if (checkMessage.Classes.Contains("error")) throw new Exception("Stale update error style");
                if (Active() == window || !Named("Открыть на GitHub").IsEffectivelyVisible)
                    throw new Exception("Missing GitHub fallback in the update prompt");
                Click("Позже"); await Idle();
                checkMessage.BringIntoView(); await Task.Delay(260);
                Preview("about");
                Console.WriteLine("PASS: security card and GitHub release link");
                Navigate("Конфигурация");
                if (window.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text == "Сохранённые пути"))
                    throw new Exception("Paths visible before unlock");
                Navigate("Мои секреты"); await Idle();
                Click("Создать контейнер"); await Idle();
                Click("Отмена"); await Idle();
                if (manager.Exists) throw new Exception("Cancelled TPM warning created a vault");
                Click("Создать контейнер"); await Idle(); Click("Подтверждаю"); await Idle();
                var creation = Active().GetVisualDescendants().OfType<TextBox>().ToArray();
                if (Active() == window || !creation[0].IsFocused) throw new Exception("Missing creation dialog focus");
                creation[0].Text = creation[1].Text = "disposable test password";
                Click("Создать"); await Idle();
                if (!manager.IsOpen) throw new Exception("Create dialog failed");
                Navigate("Мои секреты"); await Idle();
                manager.SaveProject(new StudioProject(Guid.Empty, "Work"));
                window.Width = 1420; await Idle();
                T Field<T>(string name) where T : Control => Active().GetVisualDescendants().OfType<T>().Single(c =>
                    Avalonia.Automation.AutomationProperties.GetName(c) == name);
                void Inline(string fieldName, string action)
                {
                    var tools = (StackPanel)Field<TextBox>(fieldName).InnerRightContent!;
                    tools.Children.OfType<Button>().Single(b => Avalonia.Automation.AutomationProperties.GetName(b) == action)
                        .RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
                }
                Navigate("Конфигурация"); await Idle();
                var sopsToggle = window.GetVisualDescendants().OfType<CheckBox>().Single(c => Equals(c.Content, "SOPS"));
                manager.Lock();
                sopsToggle.IsChecked = true; await Idle();
                if (Active() == window) throw new Exception("Enabling SOPS did not prompt");
                Click("Отмена"); await Idle();
                if (sopsToggle.IsChecked == true || manager.IsOpen) throw new Exception("SOPS cancellation");
                sopsToggle.IsChecked = true; await Idle();
                Active().GetVisualDescendants().OfType<TextBox>().Single().Text = "disposable test password";
                Click("Открыть"); await Idle();
                if (sopsToggle.IsChecked != true || !manager.IsOpen) throw new Exception("SOPS unlock");
                sopsToggle.IsChecked = false; await Idle();
                var source = Field<TextBox>("JSON");
                source.Text = "{\n  // Services\n  services: [\n    { name: 'studio', port: 8080 }, // primary\n    { name: 'worker', port: 9000 },\n  ],\n  debug: true,\n}";
                await Task.Delay(350);
                if (window.GetVisualDescendants().OfType<Border>().Count(b =>
                    b.Classes.Contains("editorDivider") && b.IsEffectivelyVisible) != 5)
                    throw new Exception("Editor section separators missing");
                var searchBox = Field<TextBox>("Поиск");
                var editorSurface = source.GetVisualDescendants().OfType<Border>().Single(b => b.Name == "PART_BorderElement");
                foreach (var (theme, color) in new[] { (ThemeVariant.Light, "#F4F6F5"), (ThemeVariant.Dark, "#141A20") })
                {
                    window.RequestedThemeVariant = theme;
                    searchBox.Focus(); await Idle();
                    void CheckSurface()
                    {
                        if (editorSurface.BorderThickness != default ||
                            editorSurface.Background is not ISolidColorBrush fill || fill.Color != Color.Parse(color))
                            throw new Exception("Editor background or focus border");
                    }
                    CheckSurface();
                    // Exercise the theme states without moving the user's desktop pointer.
                    var states = (Avalonia.Controls.IPseudoClasses)source.Classes;
                    states.Set(":pointerover", true); await Idle();
                    CheckSurface();
                    source.Focus(); await Idle();
                    CheckSurface();
                    states.Set(":pointerover", false); await Idle();
                    CheckSurface();
                    Preview(theme == ThemeVariant.Light ? "sections-light" : "sections");
                    var presenter = source.GetVisualDescendants().OfType<SourcePresenter>().Single();
                    var colors = presenter.TextLayout.TextLines.SelectMany(l => l.TextRuns)
                        .Select(run => run.Properties?.ForegroundBrush).OfType<ISolidColorBrush>()
                        .Select(brush => brush.Color).Distinct().ToArray();
                    if (colors.Length < 6) throw new Exception("Missing syntax colors: " + string.Join(", ", colors));
                }
                Console.WriteLine("PASS: stable source background on hover and focus in both themes");
                var searchPath = Field<CheckBox>("Поиск по пути");
                if (searchPath.IsChecked == true || searchBox.InnerRightContent is not Button magnifier)
                    throw new Exception("Search controls");
                searchBox.Focus();
                searchBox.Text = "NAME"; await Idle();
                int firstMatch = source.SelectionStart;
                if (source.SelectedText != "name") throw new Exception("Literal search");
                if (!Equals(ToolTip.GetTip(magnifier), "Очистить поиск")) throw new Exception("Missing search clear button");
                searchBox.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Enter }); await Idle();
                if (source.SelectionStart <= firstMatch) throw new Exception("Next match");
                await Task.Delay(100);
                Preview("search");
                searchBox.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Enter,
                    KeyModifiers = KeyModifiers.Shift });
                await Idle();
                if (source.SelectionStart != firstMatch || !searchBox.IsFocused) throw new Exception("Previous match");
                magnifier.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent)); await Idle();
                if (searchBox.Text != "" || !Equals(ToolTip.GetTip(magnifier), "Поиск (Ctrl+F)")) throw new Exception("Clear search");
                var originalSample = source.Text;
                source.Text = "[\r\n" + string.Concat(Enumerable.Repeat("  1,\r\n", 100)) + "  \"target\"\r\n]";
                await Task.Delay(350);
                searchBox.Text = "target"; await Task.Delay(180);
                var scroller = source.GetVisualDescendants().OfType<ScrollViewer>().First();
                if (scroller.Offset.Y <= 0 || source.SelectedText != "target" ||
                    window.GetVisualDescendants().OfType<ConfigurationLines>().Single().CurrentLine != 102)
                    throw new Exception("Search scroll and CRLF line number");
                source.Text = originalSample; await Task.Delay(350);
                searchPath.IsChecked = true;
                Field<TextBox>("Поиск").Text = "services.0.name";
                await Task.Delay(150);
                if (source.SelectedText != "'studio'") throw new Exception("JSON path navigation");
                Field<TextBox>("Поиск").Text = "services"; await Task.Delay(240);
                if (source.SelectedText != "") throw new Exception("Array should not select contents");
                Preview("brackets");
                Field<TextBox>("Поиск").Text = "services.0.name"; await Task.Delay(150);
                Preview("json");
                Field<CheckBox>("Дерево").IsChecked = true; await Idle();
                Preview("path-navigation");
                Navigate("Перейти к узлу $.services[0]"); await Idle();
                var routeTree = Field<TreeView>("Дерево ключей");
                if (routeTree.SelectedItem is not TreeViewItem { Tag: JsonItem { Name: "0" } } ||
                    Field<TextBox>("Имя поля").Text != "[0]") throw new Exception("Array breadcrumb");
                Navigate("Перейти к узлу $.services"); await Idle();
                if (routeTree.SelectedItem is not TreeViewItem { Tag: JsonItem { Name: "services" } } ||
                    Field<TextBox>("Имя поля").Text != "services") throw new Exception("Parent breadcrumb");
                Navigate("Перейти к узлу $"); await Idle();
                if (routeTree.SelectedItem != routeTree.Items[0] || Field<TextBox>("Имя поля").Text != "$")
                    throw new Exception("Root breadcrumb");
                Navigate("Назад по истории"); await Idle();
                if (Field<TextBox>("Имя поля").Text != "services") throw new Exception("History back");
                Preview("tree-history");
                void Shortcut(Key key, KeyModifiers modifiers)
                {
                    var args = new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = key, KeyModifiers = modifiers };
                    window.RaiseEvent(args);
                    if (!args.Handled) throw new Exception("Unhandled keyboard shortcut " + key);
                }
                if (window.GetVisualDescendants().OfType<Button>().Any(b =>
                    Avalonia.Automation.AutomationProperties.GetName(b) == "Вперёд по истории"))
                    throw new Exception("Unexpected forward button");
                Shortcut(Key.Right, KeyModifiers.Alt); await Idle();
                Shortcut(Key.Left, KeyModifiers.Alt); await Idle();
                if (Field<TextBox>("Имя поля").Text != "services") throw new Exception("Alt+Left");
                Shortcut(Key.Right, KeyModifiers.Alt); await Idle();
                if (routeTree.SelectedItem != routeTree.Items[0]) throw new Exception("History forward");
                var nodeHandle = window.TryGetPlatformHandle()!.Handle;
                var historyPoint = 0x00300030;
                foreach (int sideButton in new[] { 1, 2 })
                {
                    SendMessageW(nodeHandle, 0x020B, (sideButton << 16) | (sideButton == 1 ? 32 : 64), historyPoint);
                    SendMessageW(nodeHandle, 0x020C, sideButton << 16, historyPoint);
                    await Idle();
                    if (Field<TextBox>("Имя поля").Text != (sideButton == 1 ? "services" : "$"))
                        throw new Exception("Mouse node history");
                }
                Field<CheckBox>("Дерево").IsChecked = false; await Idle();
                Console.WriteLine("PASS: clickable ancestors and synchronized tree selection");
                Field<TextBox>("Поиск").Text = "";
                await Task.Delay(180); // Allow the source presenter to lay out after switching from the tree.
                int NodePoint(Control control, double x, double y)
                {
                    var pt = control.TranslatePoint(new Point(x, y), window)!.Value * window.RenderScaling;
                    return (int)pt.X | ((int)pt.Y << 16);
                }
                var sourcePoint = NodePoint(source, 42, 52);
                SendMessageW(nodeHandle, 0x0200, 0, sourcePoint);
                SendMessageW(nodeHandle, 0x0201, 1, sourcePoint);
                SendMessageW(nodeHandle, 0x0202, 0, sourcePoint);
                await Idle();
                if (Field<TextBox>("Имя поля").Text != "services" || !Field<TextBox>("Имя поля").IsEffectivelyVisible)
                    throw new Exception("Source click missed array: " + Field<TextBox>("Имя поля").Text);
                var viewMode = Field<CheckBox>("Дерево");
                viewMode.IsChecked = true; await Task.Delay(180);
                if (Field<TextBox>("Имя поля").Text != "services") throw new Exception("Lost selection on view change");
                if (Field<TextBox>("Значение JSON").Text != "Массив · 2 элемента" ||
                    window.GetVisualDescendants().OfType<CheckBox>().Any(c => Equals(c.Content, "Шифровать")))
                    throw new Exception("Collection count or old checkbox");
                Preview("nodes");
                Navigate("Изменить имя"); await Idle();
                Field<TextBox>("Имя поля").Text = "apps"; await Idle();
                var renameTree = Field<TreeView>("Дерево ключей");
                var sibling = (TreeViewItem)((TreeViewItem)renameTree.Items[0]!).Items[1]!;
                var siblingPoint = NodePoint((Border)sibling.Header!, 15, 10);
                SendMessageW(nodeHandle, 0x0200, 0, siblingPoint);
                SendMessageW(nodeHandle, 0x0201, 1, siblingPoint);
                SendMessageW(nodeHandle, 0x0202, 0, siblingPoint);
                await Task.Delay(450);
                if (Field<TextBox>("Имя поля").Text != ((JsonItem)sibling.Tag!).Name) throw new Exception("Click after rename");
                if (!source.Text!.Contains("apps") || !source.Text.Contains("worker")) throw new Exception("Rename array");
                Navigate("Закрыть карточку"); await Idle();
                window.Width = 1030; await Task.Delay(180);
                var treeRoot = (TreeViewItem)Field<TreeView>("Дерево ключей").Items[0]!;
                var appsHeader = (Border)((TreeViewItem)treeRoot.Items[0]!).Header!;
                var debugHeader = (Border)((TreeViewItem)treeRoot.Items[1]!).Header!;
                var origin = NodePoint(debugHeader, 15, 10);
                var nodeDestination = NodePoint(appsHeader, 15, 3);
                SendMessageW(nodeHandle, 0x0200, 0, origin);
                SendMessageW(nodeHandle, 0x0201, 1, origin);
                SendMessageW(nodeHandle, 0x0200, 1, nodeDestination);
                await Idle();
                if (!window.GetVisualDescendants().OfType<Canvas>().Any(c => c.IsEffectivelyVisible &&
                    c.Children.FirstOrDefault() is Border { Height: 3, IsVisible: true } stripe && stripe.Bounds.Width > 100 &&
                    c.Children.Last() is Border { Child: TextBlock { Text: "debug" } }))
                    throw new Exception("Missing drag feedback");
                Preview("tree-drag");
                SendMessageW(nodeHandle, 0x0202, 0, nodeDestination);
                await Task.Delay(450);
                if (source.Text.IndexOf("debug") > source.Text.IndexOf("apps")) throw new Exception("Node drag");
                Navigate("Закрыть карточку"); await Idle();
                window.Width = 1420; await Task.Delay(180);
                var appsItem = (TreeViewItem)((TreeViewItem)Field<TreeView>("Дерево ключей").Items[0]!).Items[1]!;
                var rightPoint = NodePoint((Border)appsItem.Header!, 15, 10);
                SendMessageW(nodeHandle, 0x0200, 0, rightPoint);
                SendMessageW(nodeHandle, 0x0204, 2, rightPoint);
                SendMessageW(nodeHandle, 0x0205, 0, rightPoint);
                await Task.Delay(180);
                var nodeMenu = (MenuFlyout)appsItem.ContextFlyout!;
                if (!nodeMenu.IsOpen) throw new Exception("No context menu on node");
                nodeMenu.Items.OfType<MenuItem>().Single(m => Equals(m.Header, "Добавить узел"))
                    .RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(MenuItem.ClickEvent));
                nodeMenu.Hide(); await Idle();
                Field<ComboBox>("Тип значения").SelectedItem = "Объект"; await Idle();
                Preview("add-node");
                Click("Создать"); await Task.Delay(450);
                if (Field<TextBox>("Имя поля").Text != "[2]") throw new Exception("New object selection");
                Navigate("Добавить узел"); await Idle();
                Field<TextBox>("Имя поля").Text = "key";
                Field<TextBox>("Значение").Text = "private"; await Idle();
                Click("Создать"); await Task.Delay(450);
                if (!source.Text.Contains("private")) throw new Exception("New field");
                Navigate("Изменить значение"); await Idle();
                void EditKey(Key key, KeyModifiers modifiers = KeyModifiers.None)
                {
                    var editor = Field<TextBox>("Значение JSON");
                    if (!editor.IsFocused || editor.IsReadOnly) throw new Exception($"Missing editor focus for {key}");
                    var args = new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = key, KeyModifiers = modifiers };
                    editor.RaiseEvent(args);
                    if (!args.Handled) throw new Exception($"Unhandled editor key {key}");
                }
                async Task ChooseType(string name)
                {
                    var picker = Nav("Тип поля");
                    for (int i = 0; i < 80 && (!picker.IsEffectivelyVisible || !picker.IsEffectivelyEnabled ||
                        !Field<TextBox>("Значение JSON").IsFocused); i++) await Task.Delay(25);
                    if (!picker.IsEffectivelyVisible || !picker.IsEffectivelyEnabled)
                        throw new Exception($"Type picker unavailable before click: {name}, {Field<TextBox>("Значение JSON").IsReadOnly}");
                    await Task.Delay(150);
                    // Hit-test the actual control. Dispatch move/down/up together so an unrelated
                    // desktop cursor update cannot clear the simulated hover between messages.
                    var center = new Point(picker.Bounds.Width / 2, picker.Bounds.Height / 2);
                    var hit = window.InputHitTest(picker.TranslatePoint(center, window)!.Value) as Visual;
                    if (hit != picker && hit?.FindAncestorOfType<Button>() != picker)
                        throw new Exception($"Picker not hit: {name}, {hit}, {picker.TranslatePoint(default, window)}");
                    var pos = NodePoint(picker, center.X, center.Y);
                    SendMessageW(nodeHandle, 0x0200, 0, pos);
                    SendMessageW(nodeHandle, 0x0201, 1, pos);
                    SendMessageW(nodeHandle, 0x0202, 0, pos);
                    await Task.Delay(150);
                    var menu = (MenuFlyout)picker.Flyout!;
                    if (!menu.IsOpen || Field<TextBox>("Значение JSON").IsReadOnly) throw new Exception($"Type menu not open {picker.Bounds} {picker.IsEffectivelyVisible} {picker.IsPointerOver} {menu.IsOpen} {picker.IsFocused} {picker.TranslatePoint(default, window)}");
                    menu.Items.OfType<MenuItem>().Single(m => m.IsVisible && Equals(m.Header, name))
                        .RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(MenuItem.ClickEvent));
                    menu.Hide(); await Idle();
                }
                await ChooseType("Число");
                if (!window.GetVisualDescendants().OfType<TextBlock>().Any(x => x.Text?.StartsWith("Введите число.") == true && x.IsEffectivelyVisible))
                    throw new Exception("Missing type validation on choice");
                Preview("inline-error");
                Nav("Закрыть карточку").Focus(); await Task.Delay(160);
                Preview("invalid-dialog");
                Click("Продолжить редактирование"); await Idle();
                if (Field<TextBox>("Значение JSON").Text != "private") throw new Exception("Lost invalid text");
                await ChooseType("Строка");
                Field<TextBox>("Значение JSON").Text = "1";
                Nav("Закрыть карточку").Focus(); await Task.Delay(420);
                if (!source.Text.Contains("\"1\"")) throw new Exception("String lost quotes");
                Navigate("Изменить значение"); await Idle();
                await ChooseType("Число");
                Nav("Закрыть карточку").Focus(); await Task.Delay(420);
                if (source.Text.Contains("\"1\"") || Field<TextBox>("Значение JSON").Text != "1") throw new Exception("Number conversion");
                Navigate("Изменить значение"); await Idle();
                await ChooseType("null");
                EditKey(Key.Enter); await Task.Delay(450);
                if (!source.Text.Contains("null") || source.Text.Contains("\"null\"") ||
                    !Field<TextBox>("Значение JSON").IsReadOnly) throw new Exception("Typed null on Enter");
                Navigate("Изменить значение"); await Idle();
                await ChooseType("Строка");
                EditKey(Key.Enter); await Task.Delay(450);
                if (!source.Text.Contains("\"null\"")) throw new Exception("String null on Enter");
                Console.WriteLine("PASS: focus loss, tree click after rename, string and numeric type selection");
                Preview("node-actions");
                Navigate("Удалить узел"); await Idle(); Click("Нет"); await Idle();
                if (!source.Text.Contains("key")) throw new Exception("Delete cancelled");
                Navigate("Удалить узел"); await Idle(); Click("Да"); await Task.Delay(450);
                if (source.Text.Contains("key")) throw new Exception("Delete child");
                var cloneMenu = (MenuFlyout)Nav("Создать копию").Flyout!;
                cloneMenu.ShowAt(Nav("Создать копию")); await Idle();
                cloneMenu.Items.OfType<MenuItem>().Single(m => Equals(m.Header, "Копировать без значений"))
                    .RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(MenuItem.ClickEvent));
                cloneMenu.Hide(); await Task.Delay(450);
                if (Field<TextBox>("Имя поля").Text != "[3]") throw new Exception("Array template selection");
                Navigate("Добавить узел"); await Idle();
                Field<TextBox>("Имя поля").Text = "enabled";
                Field<ComboBox>("Тип значения").SelectedItem = "Логическое значение"; await Idle();
                Field<ComboBox>("Значение").SelectedItem = "true"; await Idle();
                Click("Создать"); await Task.Delay(450);
                if (Field<TextBox>("Значение JSON").Text != "true") throw new Exception("Boolean value");
                Navigate("Изменить значение"); await Idle();
                Field<TextBox>("Значение JSON").Text = "nope"; await Idle();
                if (!window.GetVisualDescendants().OfType<TextBlock>().Any(x => x.Text == "Введите true или false." && x.IsEffectivelyVisible))
                    throw new Exception("Missing type error");
                Nav("Закрыть карточку").Focus(); await Task.Delay(150);
                Click("Отменить правку"); await Idle();
                if (Field<TextBox>("Значение JSON").Text != "true") throw new Exception("Discard invalid edit");
                Navigate("Изменить значение"); await Idle();
                Field<TextBox>("Значение JSON").Text = "false";
                Field<TextBox>("Значение JSON").RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Escape });
                await Idle();
                if (Field<TextBox>("Значение JSON").Text != "true") throw new Exception("Escape did not cancel edit");
                cloneMenu.ShowAt(Nav("Создать копию")); await Idle();
                cloneMenu.Items.OfType<MenuItem>().Single(m => Equals(m.Header, "Копировать со значениями"))
                    .RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(MenuItem.ClickEvent));
                cloneMenu.Hide(); await Idle();
                if (Field<TextBox>("Имя поля").Text != "enabled_copy") throw new Exception("Duplicate name");
                Click("Создать копию"); await Task.Delay(450);
                if (Field<TextBox>("Имя поля").Text != "enabled_copy" || Field<TextBox>("Значение JSON").Text != "true")
                    throw new Exception("Duplicate with value");
                Console.WriteLine("PASS: right-click node menu, add object, add string, cancel and delete");
                viewMode.IsChecked = false; await Idle();
                Navigate("Закрыть карточку"); await Idle();
                window.Width = 1420; await Task.Delay(160);
                Console.WriteLine("PASS: source click, shared node card, array rename and mouse drag");
                const string example = """{title: '\u0417\u0430\u043F\u0438\u0441\u044C', services: [{name:'studio',port:8080}, {name:'worker',port:9000}], debug:true}""";
                source.Text = example;
                await Task.Delay(350);
                async Task TextAction(string name)
                {
                    var button = Nav("Действия с текстом");
                    if (!button.IsEnabled || !button.IsVisible) throw new Exception("Unavailable actions: " + name);
                    var item = ((MenuFlyout)button.Flyout!).Items.OfType<MenuItem>().Single(i => Equals(i.Header, name) && i.IsVisible);
                    item.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(MenuItem.ClickEvent));
                    await Task.Delay(350);
                }
                await TextAction("Декодировать Unicode");
                await TextAction("Форматировать");
                if (!source.Text.Contains("Запись") || !source.Text.Contains('\n') || !Nav("Копировать JSON").IsEnabled)
                    throw new Exception("Unicode or formatted view");
                Preview("formatted");
                await TextAction("Сжать");
                if (source.Text.Contains('\n') || !source.Text.Contains("Запись")) throw new Exception("Compact view");
                source.Text = "services:\n  - id: 1\n"; await Task.Delay(350);
                await TextAction("Сжать");
                if (!source.Text.StartsWith('{') || !Equals(Field<ComboBox>("Формат текста").SelectedItem, "YAML"))
                    throw new Exception("Auto YAML changed format on compaction");
                await TextAction("Форматировать");
                if (!source.Text.Contains("- id: 1")) throw new Exception("YAML format");
                Field<ComboBox>("Формат текста").SelectedIndex = 0;
                source.Text = "{\n a: ]}"; await Task.Delay(350);
                if (Nav("Действия с текстом").IsEnabled) throw new Exception("Actions on broken input");
                var gutter = window.GetVisualDescendants().OfType<ConfigurationLines>().Single();
                var jump = gutter.Marker;
                if (jump.Content is not PathIcon { Foreground: ISolidColorBrush markerInk } ||
                    markerInk.Color != Color.Parse(window.ActualThemeVariant == ThemeVariant.Dark ? "#FF928A" : "#B32630"))
                    throw new Exception("Line diagnostic color");
                if (!jump.IsEffectivelyVisible || ToolTip.GetTip(jump) is not string message ||
                    !message.StartsWith("Строка 2, столбец 5 · ")) throw new Exception("Missing line diagnostic");
                jump.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent)); await Idle();
                if (source.SelectedText != "]" || gutter.CurrentLine != 2) throw new Exception("Error jump");
                if (!window.GetVisualDescendants().OfType<TextBlock>().Any(t =>
                    t.Text == message && t.Classes.Contains("error") && t.IsEffectivelyVisible))
                    throw new Exception("Missing full syntax error in workspace");
                Preview("line-error");
                searchPath.IsChecked = false;
                searchBox.Text = "a:"; await Idle();
                if (source.SelectedText != "a:") throw new Exception("Search in invalid document");
                searchPath.IsChecked = true;
                Field<TextBox>("JSON").Text = ""; Field<TextBox>("Поиск").Text = ""; Field<ComboBox>("Формат текста").SelectedIndex = 0; await Idle();
                source.Text = "[" + string.Join(",", Enumerable.Range(0, 410)) + "]";
                await Task.Delay(350);
                if (jump.IsVisible) throw new Exception("Stale line diagnostic");
                Field<TextBox>("Поиск").Text = "378";
                await Task.Delay(150);
                if (source.SelectedText != "378") throw new Exception("Path to distant array element failed");
                Field<TextBox>("JSON").Text = ""; Field<TextBox>("Поиск").Text = ""; Field<ComboBox>("Формат текста").SelectedIndex = 0; await Idle();
                source.Text = "[database]\nhost=localhost\nport=5432";
                await Task.Delay(350);
                if (!Named("Сохранить").IsEffectivelyVisible || Named("Сохранить как…").IsEffectivelyVisible)
                    throw new Exception("Untitled document actions");
                Field<ComboBox>("Конвертация").SelectedItem = ".env"; await Idle();
                await TextAction("Форматировать");
                if (!source.Text.Contains("port = 5432") ||
                    ((MenuFlyout)Nav("Действия с текстом").Flyout!).Items.OfType<MenuItem>().Count(i => i.IsVisible) != 1)
                    throw new Exception("INI text actions");
                Console.WriteLine("PASS: text action menu, JSON5, automatic YAML, syntax errors, INI");
                Preview("ini");
                Click("Преобразовать"); await Idle(); Click("Да"); await Task.Delay(450);
                if (!source.Text.Contains("database__host=localhost") || !Equals(Field<ComboBox>("Формат текста").SelectedItem, ".env"))
                    throw new Exception("INI to dotenv conversion");
                Preview("dotenv");
                Field<TextBox>("JSON").Text = ""; Field<TextBox>("Поиск").Text = ""; Field<ComboBox>("Формат текста").SelectedIndex = 0; await Idle();
                source.Text = "{\"tab\":1}";
                Navigate("Новая вкладка"); await Idle();
                if (!string.IsNullOrEmpty(Field<TextBox>("JSON").Text)) throw new Exception("New tab contains another buffer");
                Navigate("Без имени 1"); await Idle();
                if (Field<TextBox>("JSON").Text != source.Text) throw new Exception("Tab text lost");
                void CheckCenteredMenu(string title)
                {
                    var row = (StackPanel)Nav(title).Content!;
                    var center = row.TranslatePoint(new Point(row.Bounds.Width / 2, 0), window)!.Value.X;
                    var footerTools = (StackPanel)full.Parent!;
                    var expectedCenter = footerTools.TranslatePoint(new Point(footerTools.Bounds.Width / 2, 0), window)!.Value.X;
                    if (Math.Abs(center - expectedCenter) > 2) throw new Exception("Menu switch not centered");
                }
                CheckCenteredMenu("Основное меню");
                Navigate("Основное меню"); await Idle();
                CheckCenteredMenu("Меню редактора");
                if (!Nav("Мои секреты").IsEffectivelyVisible) throw new Exception("Main menu missing");
                Navigate("Меню редактора"); await Idle();
                await Task.Delay(320);
                Preview("tabs");
                var tabButton = Nav("Новая вкладка");
                if (tabButton.TranslatePoint(default, window)!.Value.X <= Nav("Без имени 2").TranslatePoint(default, window)!.Value.X)
                    throw new Exception("New tab button precedes last tab");
                var tabHandle = window.TryGetPlatformHandle()!.Handle;
                int TabPoint(Button tab, double x)
                {
                    var point = tab.TranslatePoint(new Point(x, 14), window)!.Value;
                    return (int)(point.X * window.RenderScaling) | ((int)(point.Y * window.RenderScaling) << 16);
                }
                var press = TabPoint(Nav("Без имени 1"), 18);
                var drop = TabPoint(Nav("Без имени 2"), 84);
                SendMessageW(tabHandle, 0x0200, 0, press);
                SendMessageW(tabHandle, 0x0201, 1, press);
                SendMessageW(tabHandle, 0x0200, 1, drop);
                await Idle();
                SendMessageW(tabHandle, 0x0202, 0, drop);
                await Idle();
                if (Nav("Без имени 1").TranslatePoint(default, window)!.Value.X <= Nav("Без имени 2").TranslatePoint(default, window)!.Value.X)
                    throw new Exception("Drag reorder failed");
                if (tabButton.TranslatePoint(default, window)!.Value.Y > 3 ||
                    Nav("Основное меню").TranslatePoint(default, window)!.Value.Y >= quick.TranslatePoint(default, window)!.Value.Y)
                    throw new Exception("Tab strip or menu switch misplaced");
                Navigate("Режим боковой панели"); await Idle();
                Navigate("Режим боковой панели"); await Idle();
                tabButton = Nav("Новая вкладка"); // Dragging rebuilds the strip. Hit-test the live button.
                var tabOrigin = tabButton.TranslatePoint(default, window);
                if (Nav("Без имени 2").TranslatePoint(default, window)!.Value.X > 90 || !Nav("Документ").IsEffectivelyVisible)
                    throw new Exception("Editor forced wide rail");
                Preview("compact");
                Navigate("Документ"); await Idle();
                if (tabOrigin != tabButton.TranslatePoint(default, window) || !Named("Сохранить").IsEffectivelyVisible ||
                    Named("Открыть…").IsEffectivelyVisible) throw new Exception("Document drawer");
                Preview("drawer");
                await Task.Delay(320); // Wait for the collapsed rail to reach the compositor before hit testing.
                var targetPoint = tabButton.TranslatePoint(new Point(14, 14), window)!.Value;
                var hit = window.InputHitTest(targetPoint) as Control;
                if (hit != tabButton && hit?.GetVisualAncestors().Contains(tabButton) != true)
                    throw new Exception($"Editor drawer intercepted tab clicks at {targetPoint} ({hit?.GetType().Name})");
                Navigate("Файл и формат"); await Idle();
                if (!Named("Открыть…").IsEffectivelyVisible) throw new Exception("Source drawer");
                Field<TextBox>("JSON").RaiseEvent(new Avalonia.Input.KeyEventArgs {
                    RoutedEvent = Avalonia.Input.InputElement.KeyDownEvent, Key = Avalonia.Input.Key.Escape });
                await Idle();
                if (Named("Открыть…").IsEffectivelyVisible) throw new Exception("Escape did not dismiss drawer");
                Navigate("Основное меню"); await Idle();
                if (!Nav("Мои секреты").IsEffectivelyVisible) throw new Exception("Compact navigation");
                Navigate("Меню редактора"); await Idle();
                Navigate("Режим боковой панели"); await Idle();
                if (!Named("Открыть…").IsEffectivelyVisible || Field<TextBox>("JSON").Text != source.Text)
                    throw new Exception("Lost editor on rail change");
                Console.WriteLine("PASS: tab position, compact rail and editor command drawer");
                Field<TextBox>("JSON").Text = ""; Field<TextBox>("Поиск").Text = ""; Field<ComboBox>("Формат текста").SelectedIndex = 0; await Idle();
                for (int i = 3; i <= 10; i++) { Navigate("Новая вкладка"); await Idle(); }
                if (Nav("Новая вкладка").IsEnabled) throw new Exception("Tab limit");
                for (int i = 10; i >= 5; i--) { Navigate("Закрыть вкладку · Без имени " + i); await Idle(); }
                for (int i = 5; i <= 10; i++)
                {
                    Field<TextBox>("JSON").RaiseEvent(new Avalonia.Input.KeyEventArgs {
                        RoutedEvent = Avalonia.Input.InputElement.KeyDownEvent, Key = Avalonia.Input.Key.T,
                        KeyModifiers = Avalonia.Input.KeyModifiers.Control | Avalonia.Input.KeyModifiers.Shift });
                    await Idle();
                    if (i < 10) _ = Nav("Без имени " + i);
                }
                if (!Nav("Новая вкладка").IsEnabled) throw new Exception("Retained more than five closed tabs");
                for (int i = 9; i >= 2; i--) { Navigate("Закрыть вкладку · Без имени " + i); await Idle(); }
                Navigate("Новая вкладка"); await Idle();
                Navigate("Новая вкладка"); await Idle();
                Navigate("Закрыть вкладку · Без имени 2"); await Idle();
                Navigate("Новая вкладка"); await Idle();
                if (!Nav("Без имени 2").IsEffectivelyVisible || !Nav("Без имени 3").IsEffectivelyVisible)
                    throw new Exception("Free tab number was not reused");
                Shortcut(Key.T, KeyModifiers.Control | KeyModifiers.Shift); await Idle();
                for (int i = 4; i >= 2; i--) { Navigate("Закрыть вкладку · Без имени " + i); await Idle(); }
                var savedConfig = Path.Combine(directory.FullName, "untitled.json");
                window.ConfigurationSavePicker = _ => Task.FromResult(savedConfig);
                Field<TextBox>("JSON").Text = "{\"test\": 1}";
                Shortcut(Key.S, KeyModifiers.Control); await Task.Delay(500);
                window.ConfigurationSavePicker = null;
                if (!File.Exists(savedConfig) || !Nav("untitled.json").IsEffectivelyVisible) throw new Exception("Untitled save");
                var previousBytes = File.ReadAllBytes(savedConfig);
                Field<TextBox>("JSON").Text = "{\"test\": 2}"; await Task.Delay(350);
                File.WriteAllText(savedConfig, "{\"test\": 3}");
                Click("Сохранить"); await Idle();
                if (File.ReadAllText(savedConfig) != "{\"test\": 3}" || Field<TextBox>("JSON").Text != "{\"test\": 2}")
                    throw new Exception("External file conflict");
                File.WriteAllBytes(savedConfig, previousBytes);
                Console.WriteLine("PASS: external conflict preserves disk file and draft");
                Shortcut(Key.S, KeyModifiers.Control); await Task.Delay(350);
                if (File.ReadAllText(savedConfig) != "{\"test\": 2}") throw new Exception("Second save");
                bool prompted = false;
                window.ConfigurationSavePicker = _ => { prompted = true; return Task.FromResult<string>(null); };
                Shortcut(Key.S, KeyModifiers.Control | KeyModifiers.Shift); await Idle();
                window.ConfigurationSavePicker = null;
                if (!prompted || File.ReadAllText(savedConfig) != "{\"test\": 2}") throw new Exception("Save As shortcut");
                Console.WriteLine("PASS: Alt+Left/Right, immediate Ctrl+S and Ctrl+Shift+S");
                Click("Прикрепить к проекту…"); await Idle();
                Field<ComboBox>("Проект").SelectedIndex = 1; await Idle();
                Field<TextBox>("Название в проекте").Text = "Project alias";
                Preview("attach");
                Click("Сохранить"); await Task.Delay(350);
                if (manager.FileOwner(savedConfig)?.Name != "Work" || manager.Attachment(savedConfig)?.Syntax != "JSON")
                    throw new Exception("Attachment lost");
                Click("Открыть…"); await Idle(); Click("Файл проекта…"); await Idle();
                var searchFiles = Field<TextBox>("Поиск файлов проекта");
                searchFiles.Text = "alias"; await Idle();
                Field<Button>("Настройки файла · Project alias").RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
                await Idle();
                if (Field<TextBox>("Название в проекте").Text != "Project alias") throw new Exception("File alias not editable");
                var fileApiId = manager.Attachment(savedConfig)!.Id.ToString();
                var apiIdBox = Field<TextBox>("ID файла для API");
                if (!apiIdBox.IsReadOnly || apiIdBox.Text != fileApiId ||
                    !Field<Button>("Копировать ID файла").IsEffectivelyVisible) throw new Exception("File ID and copy action");
                Field<TextBox>("Название в проекте").Text = "New alias";
                Click("Сохранить"); await Idle();
                if (Field<TextBox>("Поиск файлов проекта").Text != "alias" || manager.FileLabel(savedConfig) != "New alias")
                    throw new Exception("Project file settings did not refresh");
                if (!Active().GetVisualDescendants().OfType<Button>().Any(b => Equals(b.Content, "Открыть файл…") && b.IsEffectivelyVisible))
                    throw new Exception("Missing system picker");
                Preview("project-files");
                Field<Button>(savedConfig).RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
                await Idle();
                if (Active() != window || !Nav("New alias").IsEffectivelyVisible) throw new Exception("Project file search");
                Click("Настройки файла…"); await Idle();
                if (Field<TextBox>("ID файла для API").Text != fileApiId) throw new Exception("File ID changed on rename");
                Field<ComboBox>("Проект").SelectedIndex = 0; await Idle();
                if (Field<TextBox>("ID файла для API").IsEffectivelyVisible) throw new Exception("Stale file ID shown");
                Field<ComboBox>("Проект").SelectedIndex = 1; await Idle();
                Click("Удалить из проекта"); await Idle();
                desktop.Windows.Last(w => w.IsVisible).GetVisualDescendants().OfType<Button>().Single(b => Equals(b.Content, "Отмена"))
                    .RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
                await Idle();
                if (manager.FileOwner(savedConfig) == null) throw new Exception("Cancelled file detach");
                Click("Удалить из проекта"); await Idle();
                desktop.Windows.Last(w => w.IsVisible).GetVisualDescendants().OfType<Button>().Single(b => Equals(b.Content, "Удалить из проекта"))
                    .RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
                await Task.Delay(350);
                if (manager.FileOwner(savedConfig) != null || manager.FileLabel(savedConfig) != "untitled.json" ||
                    File.ReadAllText(savedConfig) != Field<TextBox>("JSON").Text) throw new Exception("File detach");
                Console.WriteLine("PASS: file settings, project search, detach");
                Field<ComboBox>("Конвертация").SelectedItem = "YAML"; await Idle();
                Click("Преобразовать"); await Idle(); Click("Да"); await Task.Delay(450);
                if (Named("Сохранить как…").IsEffectivelyVisible || Field<TextBox>("JSON").Text.Trim() != "\"test\": 2")
                    throw new Exception("Conversion did not create an untitled tab");
                Navigate("untitled.json"); await Task.Delay(300);
                if (Field<TextBox>("JSON").Text != File.ReadAllText(savedConfig)) throw new Exception("Conversion changed source");
                Navigate("Закрыть вкладку · Без имени 1"); await Idle(); Click("Да"); await Idle();
                Navigate("Закрыть вкладку · untitled.json"); await Idle();
                Navigate("Закрыть вкладку · Без имени 1"); await Idle();
                if (!Nav("Без имени 1").IsEffectivelyVisible) throw new Exception("Last tab did not reset to 1");
                Console.WriteLine("PASS: reuse free untitled numbers after close, reopen, save, conversion and last tab");
                Navigate("Настройки"); await Idle();
                Switch("Переносить строки").IsChecked = true; await Idle();
                Preview("tab-settings");
                Navigate("Конфигурация"); await Idle();
                var wrapped = Field<TextBox>("JSON");
                if (wrapped.TextWrapping != TextWrapping.Wrap || wrapped.Bounds.Height < window.ClientSize.Height - 55)
                    throw new Exception("Full height or wrap preference");
                wrapped.Text = "[\n" + string.Join(",\n", Enumerable.Range(1, 90).Select(n => "\"" + n + new string('a',180) + "\"")) + "\n]";
                await Task.Delay(350);
                wrapped.CaretIndex = wrapped.Text.Length;
                await Task.Delay(200);
                Preview("wrapped");
                Field<TextBox>("JSON").Text = ""; Field<TextBox>("Поиск").Text = ""; Field<ComboBox>("Формат текста").SelectedIndex = 0; await Idle();
                Navigate("Основное меню"); await Idle();
                Console.WriteLine("PASS: drag reorder, untitled save, wrap setting and viewport");
                Console.WriteLine("PASS: configuration tabs, menus, limits and Ctrl+Shift+T");
                Navigate("SSH-агент"); await Idle();
                if (!window.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text == "ssh-agent offline"))
                    throw new Exception("Missing disabled service warning");
                agent.Online = true;
                Click("Обновить"); await Idle();
                Navigate("Мои секреты"); await Idle();
                Console.WriteLine("PASS: JSON live parsing, path highlighting, error jump and agent service warning");
                Navigate("Генератор паролей"); await Idle();
                Preview("standalone");
                var generatedDraft = Field<TextBox>("Пароль").Text;
                if (Field<TextBox>("Пароль").InnerRightContent is not StackPanel { Children.Count: 3 })
                    throw new Exception("Missing preview actions");
                Click("Создать новую запись"); await Idle();
                var draftInput = Field<TextBox>("Пароль");
                if (draftInput.Text != generatedDraft || manager.AllTitles.Length != 0 || draftInput.RevealPassword ||
                    !window.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text == "Новый логин и пароль"))
                    throw new Exception("Standalone password did not start a masked draft");
                Inline("Пароль", "Показать"); await Idle();
                if (!draftInput.RevealPassword) throw new Exception("Reveal failed");
                Inline("Пароль", "Скрыть"); await Idle();
                Preview("editor");
                Click("Отмена"); await Idle(); Click("Да"); await Idle();
                async Task NewEntry(string type, string action = null, bool linked = false)
                {
                    if (linked) { Click("Связать"); await Idle(); Preview("links"); }
                    var button = linked ? Named("Создать новую запись") : Nav("Добавить запись");
                    var menu = (MenuFlyout)button.Flyout!;
                    menu.ShowAt(button); await Idle();
                    var item = menu.Items.OfType<MenuItem>().Single(m => Equals(m.Header, type));
                    if (action != null)
                    {
                        if (!item.Items.OfType<MenuItem>().Any(m => Equals(m.Header, "Импорт из файла…")))
                            throw new Exception("Missing key import");
                        item = item.Items.OfType<MenuItem>().Single(m => Equals(m.Header, action));
                    }
                    item.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(MenuItem.ClickEvent));
                    for (int retry = 0; retry < 250 && !window.GetVisualDescendants().OfType<TextBox>()
                        .Any(t => Avalonia.Automation.AutomationProperties.GetName(t) == "Название записи"); retry++)
                        await Task.Delay(20);
                    await Idle();
                    if (window.GetVisualDescendants().OfType<ComboBox>().Any(b =>
                        Avalonia.Automation.AutomationProperties.GetName(b) == "Тип записи")) throw new Exception("Mutable type");
                }
                async Task RepeatImport(string type, SecretTitle existing, bool fromSops = false)
                {
                    if (fromSops)
                    {
                        Navigate("Конфигурация"); await Idle();
                        Click("Импорт ключа age…");
                    }
                    else
                    {
                        var button = Nav("Добавить запись");
                        var menu = (MenuFlyout)button.Flyout!;
                        menu.ShowAt(button); await Idle();
                        var option = menu.Items.OfType<MenuItem>().Single(m => Equals(m.Header, type));
                        option.Items.OfType<MenuItem>().Single(m => Equals(m.Header, "Импорт из файла…"))
                            .RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(MenuItem.ClickEvent));
                    }
                    for (int i = 0; i < 250 && Active() == window; i++) await Task.Delay(20);
                    if (Active().Title != "Ключ уже в контейнере") throw new Exception("No duplicate dialog for " + type);
                    await Idle();
                    if (type == "age (SOPS)") Preview("existing");
                    if (fromSops)
                    {
                        Click("Выбрать ключ"); await Idle();
                        if (!Equals(Field<ComboBox>("Ключ age").SelectedItem, existing)) throw new Exception("SOPS duplicate selection");
                        Navigate("Мои секреты"); await Idle();
                        Field<ListBox>("Записи").SelectedIndex = 0; await Idle();
                    }
                    else { Click("Открыть запись"); await Idle(); }
                    if (manager.AllTitles.Single().Id != existing.Id || Field<TextBox>("Название").Text != existing.Name ||
                        !Field<TextBox>("Приватный ключ").IsReadOnly) throw new Exception("Existing key not opened");
                }
                var previewPath = Path.Combine(directory.FullName, "demo.sops.yaml");
                var demo = await SecretGenerator.Age();
                File.WriteAllText(previewPath, "database:\n  username: demo\n  password: before\nservices:\n  - token: sample\nenvironment: dev\n");
                using (var encrypt = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(
                    Path.Combine(AppContext.BaseDirectory, "sops.exe"))
                    { UseShellExecute = false, CreateNoWindow = true,
                      ArgumentList = { "encrypt", "--age", demo.Public, "--unencrypted-regex", "^username$", "--in-place", previewPath } })!)
                {
                    await encrypt.WaitForExitAsync();
                    if (encrypt.ExitCode != 0) throw new Exception("Could not encrypt UI fixture");
                }
                window.Width = 1580; await Task.Delay(150);
                manager.OpenFile(previewPath);
                Navigate("Конфигурация"); await Idle();
                Preview("sops-empty");
                if (!Named("Открыть…").IsEffectivelyEnabled) throw new Exception("Unexpected key gate");
                Click("Открыть…"); await Idle();
                if (Active() == window || !Named("Открыть файл…").IsEffectivelyVisible) throw new Exception("Open dialog missing");
                Preview("recent");
                Field<Button>(previewPath).RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
                await Task.Delay(500);
                if (!Field<TreeView>("Дерево ключей").IsEffectivelyVisible || !Named("Сохранить как…").IsEffectivelyVisible || !Named("Сохранить").IsEffectivelyVisible) throw new Exception("No file-first tree");
                var fileTree = Field<CheckBox>("Дерево");
                fileTree.IsChecked = false;
                await Idle();
                var initialCiphertext = File.ReadAllText(previewPath);
                await TextAction("Сжать");
                var cipherBox = Field<TextBox>("JSON");
                if (!cipherBox.Text!.StartsWith('{') || cipherBox.Text.Contains("before") ||
                    !cipherBox.Text.Contains("ENC[") || File.ReadAllText(previewPath) != initialCiphertext)
                    throw new Exception("SOPS compact without key");
                await TextAction("Форматировать");
                Click("Сохранить"); await Task.Delay(450);
                if (File.ReadAllText(previewPath) != cipherBox.Text || initialCiphertext == cipherBox.Text)
                    throw new Exception("SOPS save without key after presentation-only changes");
                var safeText = cipherBox.Text;
                cipherBox.Text = safeText.Replace("demo", "modified");
                await Task.Delay(350);
                await TextAction("Сжать");
                Click("Сохранить"); await Task.Delay(250);
                if (File.ReadAllText(previewPath) != safeText || !cipherBox.Text.Contains("modified"))
                    throw new Exception("Manual SOPS edit bypassed verification");
                cipherBox.Text = safeText;
                await Task.Delay(350);
                fileTree.IsChecked = true;
                await Idle();
                Console.WriteLine("PASS: format and save SOPS without key, require key for source edits");
                Field<CheckBox>("Поиск по пути").IsChecked = true;
                Field<TextBox>("Поиск").Text = "database"; await Idle();
                manager.Lock();
                Navigate("Раскрыть · password"); await Idle();
                bool MissingKey() => window.GetVisualDescendants().OfType<TextBlock>().Any(label =>
                    label.IsEffectivelyVisible && label.Classes.Contains("error") && label.Text?.StartsWith("Не выбран ключ расшифровки.") == true);
                if (Active() == window || MissingKey()) throw new Exception("Unlock must precede missing-key feedback");
                Active().GetVisualDescendants().OfType<TextBox>().Single().Text = "disposable test password";
                Click("Открыть"); await Task.Delay(500);
                if (!MissingKey()) throw new Exception("Missing inline decryption key error");
                Preview("sops-no-key");
                Field<TextBox>("Поиск").Text = "database.password"; await Idle();
                foreach (var action in new[] { "Раскрыть", "Копировать значение", "Изменить значение" })
                {
                    Navigate(action); await Idle();
                    if (!MissingKey() || !Field<TextBox>("Значение JSON").IsReadOnly)
                        throw new Exception("Missing key must not initiate recovery: " + action);
                }
                Field<TextBox>("Поиск").Text = ""; await Idle();
                Console.WriteLine("PASS: unlock first, inline missing key on reveal, copy and edit");
                keyPath = Path.Combine(directory.FullName, "demo.age");
                SecretGenerator.WriteKey(keyPath, demo.Private, true);
                async Task ImportDemo()
                {
                    Click("Импорт ключа age…");
                    for (int i = 0; i < 200 && !window.GetVisualDescendants().OfType<Button>().Any(b =>
                        Equals(b.Content, "Сохранить запись")); i++) await Task.Delay(20);
                    await Idle();
                    if (manager.KeyCount != 0 || Field<TextBox>("Название записи").Text != "demo.age")
                        throw new Exception("SOPS draft saved prematurely");
                }
                var initialPicker = Field<ComboBox>("Ключ age");
                var originalWidth = initialPicker.Bounds.Width;
                var originalPoint = initialPicker.TranslatePoint(default, window);
                await ImportDemo();
                if (initialPicker.Bounds.Width != originalWidth || initialPicker.TranslatePoint(default, window) != originalPoint ||
                    Field<TextBox>("Название записи").TranslatePoint(default, window)!.Value.X < window.Width / 2)
                    throw new Exception("Import moved SOPS toolbar");
                window.Width = 1050; await Task.Delay(150);
                if (!initialPicker.IsEffectivelyVisible || initialPicker.IsEffectivelyEnabled ||
                    !Field<TextBox>("Название записи").IsEffectivelyVisible) throw new Exception("No narrow SOPS overlay");
                Preview("sops-overlay");
                window.Width = 1580; await Task.Delay(150);
                Click("Отмена"); await Idle(); Click("Да"); await Idle();
                await ImportDemo();
                Field<TextBox>("Название записи").Text = "Demo age";
                Preview("sops-import");
                Click("Сохранить запись"); await Idle();
                var demoKey = manager.AgeKeys.Single();
                var keys = Field<ComboBox>("Ключ age");
                if (demoKey.Name != "Demo age" || !Equals(keys.SelectedItem, demoKey) || !Named("Открыть…").IsEffectivelyEnabled)
                    throw new Exception("SOPS key not selected");
                Navigate("Мои секреты"); await Idle(); Navigate("Конфигурация"); await Idle();
                Field<ComboBox>("Ключ age").SelectedIndex = 0; await Idle();
                await Task.Delay(430);
                var sopsTree = Field<TreeView>("Дерево ключей");
                Field<CheckBox>("Поиск по пути").IsChecked = true;
                async Task WaitForSops()
                {
                    await Idle();
                    for (int i = 0; i < 500 && !sopsTree.IsEffectivelyEnabled; i++) await Task.Delay(20);
                    await Idle();
                }
                Field<TextBox>("Поиск").Text = "$"; await Task.Delay(180);
                Navigate("Раскрыть · environment"); await WaitForSops();
                if (Field<TextBox>("Имя поля").Text != "$" || !Field<TextBox>("Значение · $.environment").Text!.Contains("dev"))
                    throw new Exception("Inline reveal");
                Navigate("Скрыть · environment"); await Idle();
                if (Field<TextBox>("Значение · $.environment").Text!.Contains("dev")) throw new Exception("Inline hide");
                Field<TextBox>("Поиск").Text = "database"; await Task.Delay(180);
                const string leaveOpen = "Оставить значение открытым · $.database.password";
                const string protectPassword = "Шифровать значение · $.database.password";
                const string protectUser = "Шифровать значение · $.database.username";
                if (!Nav(leaveOpen).IsEffectivelyVisible || !Nav(protectUser).IsEffectivelyVisible ||
                    Field<TextBox>("Значение JSON").Text != "Объект · 2 элемента")
                    throw new Exception("Missing per-value SOPS controls");
                Preview("field-locks");
                var renameHost = Nav("Изменить имя · username");
                var renamePoint = NodePoint(renameHost, 17, 17);
                SendMessageW(nodeHandle, 0x0200, 0, renamePoint);
                SendMessageW(nodeHandle, 0x0201, 1, renamePoint);
                SendMessageW(nodeHandle, 0x0202, 0, renamePoint);
                await Idle();
                var nameEditor = Field<TextBox>("Имя поля");
                if (nameEditor.Text != "username" || nameEditor.IsReadOnly) throw new Exception("Inline name pencil");
                nameEditor.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Escape });
                await Idle();
                Navigate("Изменить значение · password"); await WaitForSops();
                if (!Nav("Изменить значение · username").IsEffectivelyVisible || Field<TextBox>("Значение JSON").Text != "before")
                    throw new Exception("Inline edit left the group");
                Preview("group-edit");
                var secretEditor = Field<TextBox>("Значение JSON");
                Navigate("Раскрыть"); await Idle();
                if (secretEditor.PasswordChar == '\0') throw new Exception("Expected masked edit");
                Navigate("Развернуть поле"); await Idle();
                if (secretEditor.PasswordChar == '\0' || secretEditor.IsReadOnly || !secretEditor.IsFocused)
                    throw new Exception("Expansion revealed or committed a masked SOPS value");
                Navigate("Свернуть поле"); await Idle();
                if (secretEditor.PasswordChar == '\0' || secretEditor.Text != "before")
                    throw new Exception("Collapse changed masked SOPS value");
                Field<TextBox>("Значение JSON").Text = "during";
                await Task.Delay(150);
                var usernamePoint = NodePoint(Nav("Изменить значение · username"), 17, 17);
                SendMessageW(nodeHandle, 0x0200, 0, usernamePoint);
                SendMessageW(nodeHandle, 0x0201, 1, usernamePoint);
                await Task.Delay(70);
                SendMessageW(nodeHandle, 0x0202, 0, usernamePoint);
                await WaitForSops();
                if (Field<TextBox>("Имя поля").Text != "username" || Field<TextBox>("Значение JSON").IsReadOnly)
                    throw new Exception("Cannot switch inline rows");
                EditKey(Key.Tab); await WaitForSops();
                if (Field<TextBox>("Значение JSON").Text != "during") throw new Exception("Lost inline change");
                Field<TextBox>("Значение JSON").Text = "before";
                EditKey(Key.Tab, KeyModifiers.Shift); await WaitForSops();
                if (Field<TextBox>("Имя поля").Text != "username") throw new Exception("Shift+Tab destination");
                EditKey(Key.Tab); await WaitForSops();
                if (Field<TextBox>("Значение JSON").Text != "before") throw new Exception("Shift+Tab failed to commit");
                Field<TextBox>("Значение JSON").Text = "discard";
                EditKey(Key.Escape); await Idle();
                Navigate("Изменить значение · password"); await WaitForSops();
                if (Field<TextBox>("Значение JSON").Text != "before") throw new Exception("Esc did not revert");
                EditKey(Key.Enter); await WaitForSops();
                Console.WriteLine("PASS: encrypted inline Tab, Shift+Tab, Enter and Escape");
                if (Field<TextBox>("Имя поля").Text != "database") throw new Exception("Group not restored");
                Field<TextBox>("Поиск").Text = "environment"; await Idle();
                Navigate("Оставить значение открытым · $.environment"); await Idle(); Click("Да"); await WaitForSops();
                Navigate("Изменить значение"); await Idle();
                await ChooseType("null");
                EditKey(Key.Enter); await WaitForSops();
                if (Field<TextBox>("Значение JSON").Text != "null" || !Field<TextBox>("JSON").Text!.Contains("environment: null"))
                    throw new Exception("Open SOPS field did not accept null");
                Navigate("Изменить значение"); await Idle();
                await ChooseType("Строка");
                Field<TextBox>("Значение JSON").Text = "sandbox1"; await Idle();
                Preview("string-edit");
                Nav("Закрыть карточку").Focus(); await WaitForSops();
                if (Field<TextBox>("Значение JSON").Text != "sandbox1" || !Field<TextBox>("JSON").Text!.Contains("sandbox1") ||
                    File.ReadAllText(previewPath).Contains("sandbox1")) throw new Exception("Open SOPS string edit");
                Field<TextBox>("Поиск").Text = "database"; await Idle();
                Navigate(leaveOpen); await Idle(); Click("Нет"); await Idle();
                Navigate(leaveOpen); await Idle(); Click("Да"); await WaitForSops();
                if (!Field<TextBox>("JSON").Text!.Contains("password: before") || File.ReadAllText(previewPath).Contains("password: before"))
                    throw new Exception("Expected plaintext only in editor");
                if (!Nav(protectPassword).IsEffectivelyVisible || !Nav(protectUser).IsEffectivelyVisible)
                    throw new Exception("Protection changed a sibling");
                Navigate(protectPassword); await WaitForSops();
                if (Field<TextBox>("JSON").Text!.Contains("password: before")) throw new Exception("Expected ciphertext");
                if (!Nav(leaveOpen).IsEffectivelyVisible) throw new Exception("Restoring field protection");
                Console.WriteLine("PASS: scalar locks, confirmation, cancel and restore");
                Field<TextBox>("Поиск").Text = "database.password"; await Task.Delay(150);
                if (!Nav("Раскрыть").IsEnabled || !Field<TextBox>("Значение JSON").IsReadOnly)
                    throw new Exception("SOPS should not auto-reveal values");
                if (Field<TextBox>("Значение JSON").Bounds.Width < 425 || !Nav(leaveOpen).IsEffectivelyVisible)
                    throw new Exception("Narrow value field or missing leaf lock");
                Preview("sops");
                window.Width = 1050; await Task.Delay(150);
                Preview("sops-value-overlay");
                var inputValue = Field<TextBox>("Значение JSON");
                Navigate("Раскрыть");
                for (int i = 0; i < 300 && inputValue.Text == "••••••••"; i++) await Task.Delay(20);
                if (inputValue.Text != "before") throw new Exception("Reveal selected value");
                Navigate("Изменить значение"); await Idle();
                inputValue.Text = "after";
                Nav("Закрыть карточку").Focus(); await WaitForSops();
                Click("Сохранить");
                for (int i = 0; i < 400 && !sopsTree.IsEffectivelyEnabled; i++) await Task.Delay(20);
                var check = SecretDocument.Open(previewPath);
                if (!sopsTree.IsEffectivelyEnabled || !inputValue.IsReadOnly ||
                    await manager.Reveal(check, check.Roots[0].Children[1], demoKey.Id) != "\"after\"")
                    throw new Exception("SOPS save and decrypt");
                window.Width = 1420; await Task.Delay(150);
                Field<TextBox>("Поиск").Text = "services.0.token"; await Idle();
                if (sopsTree.SelectedItem == null) throw new Exception("SOPS path search");
                var workProject = manager.Projects.Single(p => p.Name == "Work");
                manager.SaveProject(workProject with { Entries = [..workProject.Entries, demoKey.Id] });
                Click("Прикрепить к проекту…"); await Idle();
                Field<ComboBox>("Проект").SelectedIndex = 1; await Idle();
                if (Field<ComboBox>("Ключ age").SelectedIndex != 1) throw new Exception("Missing in-project key");
                Preview("attach-key");
                Click("Сохранить"); await Task.Delay(400);
                Navigate("Закрыть вкладку · demo.sops.yaml"); await Idle();
                async Task ReopenDemo()
                {
                    Click("Открыть…"); await Idle();
                    Field<Button>(previewPath).RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
                    await Task.Delay(450);
                }
                manager.Lock();
                await ReopenDemo();
                if (Active() == window) throw new Exception("Saved SOPS mode did not prompt");
                Click("Отмена"); await Task.Delay(500);
                if (!Named("Разблокировать").Classes.Contains("danger")) throw new Exception("Unlock style");
                Field<CheckBox>("Поиск по пути").IsChecked = true;
                Field<TextBox>("Поиск").Text = "database"; await Idle();
                Navigate("Копировать значение · password"); await Idle();
                if (Active() == window) throw new Exception("Missing unlock on group copy");
                Click("Отмена"); await Idle();
                if (!Nav("Раскрыть · password").IsEffectivelyEnabled) throw new Exception("Locked eye disabled");
                Navigate("Раскрыть · password"); await Idle();
                if (Active() == window) throw new Exception("Missing unlock on group reveal");
                Click("Отмена"); await Idle();
                Field<TextBox>("Поиск").Text = "database.password"; await Idle();
                Navigate("Копировать значение"); await Idle();
                if (Active() == window) throw new Exception("Missing unlock on scalar copy");
                Click("Отмена"); await Idle();
                if (!Nav("Изменить значение").IsEffectivelyEnabled) throw new Exception("Locked pencil disabled");
                Navigate("Изменить значение"); await Idle();
                if (Active() == window) throw new Exception("Missing unlock on pencil");
                Active().GetVisualDescendants().OfType<TextBox>().Single().Text = "disposable test password";
                Click("Открыть"); await Task.Delay(600);
                if ((Field<ComboBox>("Ключ age").SelectedItem as SecretTitle)?.Id != demoKey.Id)
                    throw new Exception("Saved age key missing after reopening");
                sopsTree = Field<TreeView>("Дерево ключей");
                await WaitForSops();
                var unlockedValue = Field<TextBox>("Значение JSON");
                if (unlockedValue.IsReadOnly || unlockedValue.Text != "after") throw new Exception("Edit did not resume");
                EditKey(Key.Escape); await Idle();
                Field<CheckBox>("Дерево").IsChecked = false; await Idle();
                var rawConfig = Field<TextBox>("JSON");
                if (rawConfig.IsReadOnly) throw new Exception("Read-only SOPS source");
                var healthy = rawConfig.Text!;
                var cipherStart = healthy.IndexOf("data:", healthy.IndexOf("password:", StringComparison.Ordinal), StringComparison.Ordinal) + 5;
                rawConfig.Focus();
                rawConfig.Text = healthy[..cipherStart] + "!" + healthy[(cipherStart + 1)..];
                await Task.Delay(450);
                Click("Сохранить"); await WaitForSops();
                if (File.ReadAllText(previewPath) != healthy || rawConfig.Text == healthy)
                    throw new Exception("Invalid raw ciphertext committed or draft lost");
                var bad = new Configuration(rawConfig.Text!, syntax: "YAML");
                var badField = bad.Root.Route("database.password")!.Last();
                if (bad.ReplacementSource(badField, healthy.Replace("sandbox1", "other")) != null)
                    throw new Exception("Recovery allowed unrelated changes");
                rawConfig.Text = healthy; await Task.Delay(350);
                Navigate("Закрыть вкладку · demo.sops.yaml"); await Idle();
                File.WriteAllText(previewPath, bad.Text, new System.Text.UTF8Encoding(true));
                var damagedOriginal = File.ReadAllBytes(previewPath);
                await ReopenDemo();
                sopsTree = Field<TreeView>("Дерево ключей");
                rawConfig = Field<TextBox>("JSON");
                Field<CheckBox>("Поиск по пути").IsChecked = true;
                Field<TextBox>("Поиск").Text = "database.password"; await Idle();
                Navigate("Раскрыть"); await WaitForSops();
                if (!window.GetVisualDescendants().OfType<TextBlock>().Any(t => t.IsEffectivelyVisible &&
                    t.Text?.StartsWith("Не удалось расшифровать значение.") == true))
                    throw new Exception("Missing field decryption error");
                Navigate("Изменить значение"); await WaitForSops();
                unlockedValue = Field<TextBox>("Значение JSON");
                if (unlockedValue.IsReadOnly || unlockedValue.Text != "" || unlockedValue.PasswordChar == '\0')
                    throw new Exception("Expected empty masked replacement");
                unlockedValue.Text = "repaired"; await Idle();
                EditKey(Key.Enter); await Idle();
                if (Active().Title != "Восстановление значения") throw new Exception("No recovery warning");
                Click("Отмена"); await Idle();
                if (rawConfig.Text != bad.Text || !File.ReadAllBytes(previewPath).SequenceEqual(damagedOriginal))
                    throw new Exception("Cancelled recovery changed data");
                EditKey(Key.Enter); await Idle();
                Click("Восстановить"); await WaitForSops();
                var repaired = new Configuration(rawConfig.Text!, syntax: "YAML");
                if (await manager.ReadConfiguration(repaired, demoKey.Id, repaired.Root.Route("database.password")!.Last()) != "\"repaired\"" ||
                    rawConfig.Text.Contains("repaired") || !File.ReadAllBytes(previewPath).SequenceEqual(damagedOriginal))
                    throw new Exception("SOPS field replacement or disk safety");
                Click("Сохранить"); await WaitForSops();
                var recoveryBackup = Directory.GetFiles(directory.FullName, "demo.sops.yaml.*.bak").Single();
                if (!File.ReadAllBytes(recoveryBackup).SequenceEqual(damagedOriginal) || File.ReadAllText(previewPath) != repaired.Text)
                    throw new Exception("Missing original recovery bytes or wrong output");
                Field<CheckBox>("Дерево").IsChecked = true; await Idle();
                Console.WriteLine("PASS: unlock on reveal/edit, editable source, inline failure and verified SOPS replacement");
                Click("Настройки файла…"); await Idle();
                Field<ComboBox>("Проект").SelectedIndex = 0; await Idle();
                Click("Сохранить"); await Task.Delay(400);
                Field<ComboBox>("Ключ age").SelectedIndex = 0; await Idle();
                Navigate("Закрыть вкладку · demo.sops.yaml"); await Idle();
                await ReopenDemo();
                if (Field<ComboBox>("Ключ age").SelectedItem != null) throw new Exception("Unattached file remembered key");
                Field<CheckBox>("Поиск по пути").IsChecked = true;
                Console.WriteLine("PASS: restore only attached file age key");
                Navigate("Мои секреты"); await Idle();
                manager.ConfigureFile(previewPath, workProject.Id, "YAML", demoKey.Id);
                Navigate("Удалить · Demo age"); await Idle();
                var fileFlags = Active().GetVisualDescendants().OfType<CheckBox>().ToArray();
                var detachFiles = fileFlags.Single(c => Equals(c.Content, "Удалить файлы из проекта"));
                var eraseFiles = fileFlags.Single(c => Equals(c.Content, "Удалить файлы с диска"));
                if (eraseFiles.IsEnabled || detachFiles.IsChecked == true) throw new Exception("Unsafe file defaults");
                Preview("remove-age");
                detachFiles.IsChecked = true;
                if (!eraseFiles.IsEnabled) throw new Exception("Missing delete files option");
                eraseFiles.IsChecked = true;
                detachFiles.IsChecked = false;
                if (eraseFiles.IsEnabled || eraseFiles.IsChecked == true) throw new Exception("Stale erase choice");
                Click("Удалить"); await Idle();
                if (!File.Exists(previewPath) || manager.Attachment(previewPath)?.Sops != false || manager.AgeKeys.Length != 0)
                    throw new Exception("Reset SOPS while keeping project file");
                manager.ConfigureFile(previewPath, Guid.Empty, null, Guid.Empty);
                Console.WriteLine("PASS: SOPS draft, cancel, auto-select, workspace, saved paths, tree search and encrypted selection");
                var protectedFile = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".pem");
                try
                {
                    using var rsa = System.Security.Cryptography.RSA.Create(2048);
                    var pem = rsa.ExportEncryptedPkcs8PrivateKeyPem("test-only",
                        new System.Security.Cryptography.PbeParameters(System.Security.Cryptography.PbeEncryptionAlgorithm.Aes256Cbc,
                            System.Security.Cryptography.HashAlgorithmName.SHA256, 100000));
                    await File.WriteAllTextAsync(protectedFile, pem);
                    keyPath = protectedFile;
                    var read = NewEntry("SSH-ключ", "Импорт из файла…");
                    for (int i = 0; i < 100 && !read.IsCompleted && Active() == window; i++) await Task.Delay(20);
                    if (read.IsCompleted) { await read; throw new Exception("No password prompt"); }
                    await Idle();
                    var filePassword = Field<TextBox>("Пароль файла ключа");
                    if (!filePassword.IsFocused || filePassword.RevealPassword) throw new Exception("Password focus");
                    filePassword.Text = "wrong";
                    Click("Импортировать");
                    for (int i = 0; i < 150 && !filePassword.IsEnabled; i++) await Task.Delay(20);
                    if (read.IsCompleted || !string.IsNullOrEmpty(filePassword.Text)) throw new Exception("Wrong password");
                    filePassword.Text = "test-only";
                    Click("Импортировать");
                    await read.WaitAsync(TimeSpan.FromSeconds(6));
                    if (Field<TextBox>("Алгоритм").Text != "RSA-2048") throw new Exception("PKCS8 import failed");
                    Field<TextBox>("Заметка").Text = "Test SSH note";
                    Field<TextBox>("Теги").Text = "studio, man";
                    Click("Сохранить запись"); await Idle();
                    manager.Lock();
                    manager.Unlock("disposable test password");
                    var importedKey = manager.AllTitles.Single();
                    if (!manager.ReadValue(importedKey.Id).StartsWith("-----BEGIN RSA PRIVATE KEY-----") ||
                        manager.HasValue(importedKey.Id, SecretField.Passphrase)) throw new Exception("Imported key was not saved");
                    var publicField = Field<TextBox>("Публичный ключ");
                    var privateField = Field<TextBox>("Приватный ключ");
                    if (publicField.TranslatePoint(default, window)!.Value.Y >= privateField.TranslatePoint(default, window)!.Value.Y ||
                        window.GetVisualDescendants().OfType<Button>().Any(b => Avalonia.Automation.AutomationProperties.GetName(b) == "Копировать · Теги"))
                        throw new Exception("Key order or tag copy");
                    Preview("keyfiles");
                    keyPath = Path.Combine(directory.FullName, "key.pub");
                    Navigate("Сохранить публичный ключ"); await Idle();
                    if (File.ReadAllText(keyPath).Trim() != manager.Details(importedKey.Id).PublicKey)
                        throw new Exception("Invalid public export");
                    keyPath = Path.Combine(directory.FullName, "key.pem");
                    Navigate("Сохранить приватный ключ"); await Idle();
                    Preview("protect");
                    Field<TextBox>("Пароль файла ключа").Text = "export-test";
                    Field<TextBox>("Повторите пароль").Text = "other"; await Idle();
                    if (Named("Сохранить").IsEnabled) throw new Exception("Password mismatch");
                    Field<TextBox>("Повторите пароль").Text = "export-test"; await Idle();
                    Click("Сохранить");
                    for (int i = 0; i < 500 && !File.Exists(keyPath); i++) await Task.Delay(20);
                    if ((await SecretGenerator.Import(await File.ReadAllBytesAsync(keyPath), SecretKind.Ssh, "export-test"))?.Pair.Public
                        != manager.Details(importedKey.Id).PublicKey) throw new Exception("Wrong protected key");
                    keyPath = Path.Combine(directory.FullName, "renamed-ssh");
                    SecretGenerator.WriteKey(keyPath, manager.ReadValue(importedKey.Id), true);
                    await RepeatImport("SSH-ключ", importedKey);
                    await NewEntry("Токен / API-ключ");
                    Field<TextBox>("Название записи").Text = importedKey.Name;
                    Field<TextBox>("Токен / API-ключ").Text = "duplicate test";
                    Click("Сохранить запись"); await Task.Delay(100);
                    var duplicate = window.GetVisualDescendants().OfType<TextBlock>().Single(t =>
                        t.Text == "В проекте уже есть запись с таким названием.");
                    if (duplicate.TranslatePoint(default, window)!.Value.Y <= Named("Сохранить запись").TranslatePoint(default, window)!.Value.Y ||
                        duplicate.Foreground is not ISolidColorBrush red || red.Color.R <= red.Color.G)
                        throw new Exception("Wrong duplicate error position or color");
                    Preview("duplicate");
                    var lockedVault = Path.Combine(directory.FullName, "vault.bin");
                    var originalVault = File.ReadAllBytes(lockedVault);
                    Field<TextBox>("Название записи").Text = "Locked vault test";
                    using (File.OpenRead(lockedVault))
                    {
                        Click("Сохранить запись"); await Idle();
                        if (!duplicate.IsEffectivelyVisible || !duplicate.Classes.Contains("error") ||
                            duplicate.Text?.StartsWith("Не удалось сохранить запись.") != true ||
                            Field<TextBox>("Токен / API-ключ").Text != "duplicate test" ||
                            !File.ReadAllBytes(lockedVault).SequenceEqual(originalVault))
                            throw new Exception("Save failure hidden, input lost or vault changed");
                    }
                    Console.WriteLine("PASS: locked vault save shows inline error and preserves draft and original");
                    Click("Отмена"); await Idle(); Click("Да"); await Idle();
                    manager.SelectProject(manager.Projects.Single(p => p.Name == "Work").Id);
                    Navigate("SSH-агент"); await Idle();
                    Field<ComboBox>("Выберите SSH-ключ").SelectedIndex = 0;
                    Click("Добавить в агент"); await Idle(); Click("Отмена"); await Idle();
                    if (agent.Count != 0) throw new Exception("Cancelled agent import");
                    Click("Добавить в агент"); await Idle(); Click("Добавить в агент");
                    for (int retry = 0; retry < 200 && agent.Count == 0; retry++) await Task.Delay(20);
                    await Task.Delay(100);
                    if (agent.Count != 1 || !window.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text == importedKey.Name) ||
                        window.GetVisualDescendants().OfType<Button>().Any(b => Equals(b.Content, "Добавить в агент")))
                        throw new Exception("Agent matching or duplicate suppression failed");
                    Preview("agent");
                    var pickerAgent = Field<ComboBox>("Выбор агента");
                    if (pickerAgent.SelectedIndex != 0) throw new Exception("Not auto");
                    pickerAgent.SelectedIndex = (int)AgentMode.Bitwarden; await Idle();
                    if (Field<ComboBox>("Выбор агента").SelectedIndex != (int)AgentMode.Bitwarden ||
                        window.GetVisualDescendants().OfType<Button>().Any(b => Equals(b.Content, "Добавить в агент")) ||
                        !window.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text == importedKey.Name))
                        throw new Exception("Bitwarden must be read only");
                    Preview("bitwarden");
                    keyPath = Path.Combine(directory.FullName, "agent.pub");
                    Navigate("Сохранить публичный ключ"); await Idle();
                    if (File.ReadAllText(keyPath).Trim() != manager.Details(importedKey.Id).PublicKey) throw new Exception("Agent export");
                    var agentList = Field<ListBox>("Ключи в агенте");
                    if (agentList.SelectedIndex != -1) throw new Exception("Agent selection");
                    var searchAgent = Field<TextBox>("Поиск по ключам агента");
                    var agentRow = (ListBoxItem)agentList.Items[0]!;
                    searchAgent.Text = "not-a-match"; await Idle();
                    if (agentRow.IsVisible) throw new Exception("Agent filter");
                    Click("Обновить"); await Idle();
                    searchAgent = Field<TextBox>("Поиск по ключам агента");
                    agentList = Field<ListBox>("Ключи в агенте");
                    agentRow = (ListBoxItem)agentList.Items[0]!;
                    if (searchAgent.Text != "not-a-match" || agentRow.IsVisible) throw new Exception("Agent refresh reset search");
                    searchAgent.Text = importedKey.Name; await Idle();
                    if (!agentRow.IsVisible || agentRow.Content is not Border { BorderThickness.Left: 4 })
                        throw new Exception("Missing global match or project stripe");
                    searchAgent.Text = ""; await Idle();
                    agentList.SelectedIndex = 0; await Idle();
                    if (Field<TextBox>("Приватный ключ").Text != "••••••••••••" ||
                        Field<TextBox>("Публичный ключ").Text != manager.Details(importedKey.Id).PublicKey ||
                        !Nav("Копировать · Приватный ключ").IsEnabled) throw new Exception("Agent card");
                    Preview("agent-card");
                    Navigate("Закрыть карточку"); await Idle();
                    if (agentList.SelectedIndex != -1) throw new Exception("Agent close");
                    agentList.SelectedIndex = 0; await Idle();
                    Click("Открыть секрет"); await Idle();
                    if (Field<TextBox>("Заметка").Text != "Test SSH note" || Field<TextBox>("Название").Text != importedKey.Name)
                        throw new Exception("Full agent secret");
                    if (Field<ListBox>("Ключи в агенте") != agentList || manager.CurrentProject?.Name != "Work")
                        throw new Exception("Agent switched section or project");
                    Preview("agent-secret");
                    Navigate("Закрыть карточку"); await Idle();
                    manager.SelectProject(null);
                    manager.DeleteEntry(importedKey.Id);
                    Navigate("SSH-агент"); await Idle();
                    Field<ListBox>("Ключи в агенте").SelectedIndex = 0; await Idle();
                    if (window.GetVisualDescendants().OfType<Button>().Any(b => Equals(b.Content, "Открыть секрет") ||
                        Avalonia.Automation.AutomationProperties.GetName(b) == "Копировать · Приватный ключ"))
                        throw new Exception("Unknown agent key has private actions");
                    Navigate("Мои секреты"); await Idle();
                    Console.WriteLine("PASS: file passphrase focus, retry, decrypted PKCS8 key draft");
                }
                finally { File.Delete(protectedFile); }
                await NewEntry("age (SOPS)", "Сгенерировать · X25519");
                Inline("Приватный ключ", "Показать"); await Idle();
                if (Field<TextBox>("Публичный ключ").Text?.StartsWith("age1") != true ||
                    Field<TextBox>("Приватный ключ").Text?.StartsWith("AGE-SECRET-KEY-1") != true)
                    throw new Exception("No age draft");
                Click("Отмена"); await Idle(); Click("Да"); await Idle();
                var fixture = await SecretGenerator.Age();
                keyPath = Path.Combine(directory.FullName, "identity.txt");
                SecretGenerator.WriteKey(keyPath, fixture.Private, true);
                await NewEntry("age (SOPS)", "Импорт из файла…");
                Click("Сохранить запись"); await Idle();
                manager.Lock();
                manager.Unlock("disposable test password");
                var identity = manager.AllTitles.Single();
                if (identity.Name != "identity.txt" || manager.ReadValue(identity.Id) != fixture.Private ||
                    manager.Details(identity.Id).PublicKey != fixture.Public) throw new Exception("Age import not saved");
                await RepeatImport("age (SOPS)", identity);
                await RepeatImport("age (SOPS)", identity, true);
                Console.WriteLine("PASS: SSH, age and SOPS duplicate dialogs, existing record and Bitwarden matching");
                keyPath = Path.Combine(directory.FullName, "plain.txt");
                Navigate("Сохранить приватный ключ"); await Idle();
                Click("Отмена"); await Idle();
                if (File.Exists(keyPath)) throw new Exception("Cancelled export");
                Navigate("Сохранить приватный ключ"); await Idle();
                Active().GetVisualDescendants().OfType<CheckBox>().Single().IsChecked = false;
                Click("Сохранить без пароля"); await Idle();
                if (File.ReadAllText(keyPath).Trim() != fixture.Private) throw new Exception("Unprotected age export");
                manager.DeleteEntry(identity.Id);
                Navigate("SSH-агент"); await Idle();
                if (window.GetVisualDescendants().OfType<Button>().Any(b => Equals(b.Content, "Добавить в агент")))
                    throw new Exception("Bitwarden import exposed");
                Navigate("Мои секреты"); await Idle();
                Console.WriteLine("PASS: save imported SSH/age keys, public and private export, password mismatch and cancel");
                await NewEntry("Токен / API-ключ");
                Inline("Токен / API-ключ", "Сгенерировать"); await Idle();
                if (Field<TextBox>("Токен / API-ключ").Text?.Length != 64) throw new Exception("Inline token generation failed");
                Click("Отмена"); await Idle(); Click("Да"); await Idle();
                await NewEntry("Логин и пароль");
                await ChooseFilter("Проекты", "Work");
                Field<TextBox>("Название записи").Text = "GitLab";
                Field<TextBox>("Логин").Text = "developer";
                Inline("Пароль", "Генератор паролей"); await Idle();
                if (Active() == window || Field<TextBox>("Пароль").Text?.Length != 24) throw new Exception("Missing password preview");
                Preview("generator");
                Field<NumericUpDown>("Длина пароля").Value = 32; await Idle();
                var groups = Active().GetVisualDescendants().OfType<CheckBox>().ToArray();
                foreach (var group in groups) group.IsChecked = false;
                if (Named("Применить").IsEnabled) throw new Exception("Empty character set allowed");
                groups.Single(g => g.Content?.ToString()?.StartsWith("Цифры") == true).IsChecked = true;
                Inline("Пароль", "Сгенерировать ещё"); await Idle();
                var generated = Field<TextBox>("Пароль").Text!;
                if (generated.Length != 32 || !generated.All(char.IsAsciiDigit)) throw new Exception("Password options ignored");
                Click("Применить"); await Idle();
                if (Field<TextBox>("Пароль").Text != generated) throw new Exception("Password generation failed");
                var draft = Field<TextBox>("Пароль").Text;
                Click("Отмена"); await Idle();
                if (Active().Title != "Несохранённые изменения" || !Named("Нет").IsFocused) throw new Exception("Missing discard confirmation");
                Click("Нет"); await Idle();
                Navigate("Главная"); await Idle();
                Click("Нет"); await Idle();
                quick.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent)); await Idle();
                Click("Нет"); await Idle();
                if (!manager.IsOpen) throw new Exception("Declining manual lock closed the vault");
                Inline("Пароль", "Генератор паролей"); await Idle();
                Click("Нет"); await Idle();
                window.Close(); await Idle();
                Click("Нет"); await Idle();
                if (Field<TextBox>("Пароль").Text != draft) throw new Exception("Lost password draft");
                Field<TextBox>("Теги").Text = "prod, DevOps; PROD, to remove, api"; await Idle();
                Navigate("Удалить тег · to remove"); await Idle();
                Field<TextBox>("Пароль").Text = "sample password";
                Field<TextBox>("Заметка").Text = "visible note";
                Field<TextBox>("Защищённая заметка").Text = "private note";
                Click("Сохранить запись"); await Idle();
                if (window.GetVisualDescendants().OfType<TextBox>().Any(t => t.Text is "sample password" or "private note"))
                    throw new Exception("Protected text visible after saving");
                if (!Field<TextBox>("Логин").IsReadOnly || Field<TextBox>("Пароль").Text != "••••••••••••" ||
                    Field<TextBox>("Защищённая заметка").Text != Field<TextBox>("Пароль").Text)
                    throw new Exception("Invalid secret card");
                Navigate("Показать · Пароль"); await Idle();
                if (Field<TextBox>("Пароль").Text != "sample password") throw new Exception("Reveal failed");
                Navigate("Скрыть · Пароль"); await Idle();
                Preview("table");
                Navigate("Экспорт записи"); await Idle();
                if (Field<ToggleSwitch>("Выбранные проекты").IsEffectivelyVisible) throw new Exception("Single export scope");
                Click("Отмена"); await Idle();
                Navigate("Изменить"); await Idle();
                Field<TextBox>("Пароль").Text = "replacement";
                Field<TextBox>("Заметка").Text = "second note";
                Click("Сохранить запись"); await Idle();
                async Task ViewOldVersion()
                {
                    Navigate("История изменений"); await Idle();
                    var picker = Field<ComboBox>("Версия");
                    if (Active() == window || picker.SelectedItem?.ToString()?.Contains("Текущая") != true)
                        throw new Exception("No current version");
                    Preview("versions");
                    picker.SelectedIndex = 1;
                    Click("Просмотреть"); await Idle();
                }
                Field<TextBox>("Поиск записей").Text = "GitLab"; await Idle();
                if (Named("Преобразовать в токен / API-ключ").IsEnabled)
                    throw new Exception("Login with a username can be converted to a token");
                await ViewOldVersion();
                if (Field<TextBox>("Пароль").Text != "••••••••••••" || Field<TextBox>("Заметка").Text != "visible note")
                    throw new Exception("Wrong history preview");
                if (window.GetVisualDescendants().OfType<Button>().Any(b =>
                    Avalonia.Automation.AutomationProperties.GetName(b) is "Копировать · Создано" or "Копировать · Изменено"))
                    throw new Exception("Unexpected date tools");
                Preview("history");
                Navigate("Показать · Пароль"); await Idle();
                if (Field<TextBox>("Пароль").Text != "sample password") throw new Exception("History reveal");
                Click("Восстановить"); await Idle(); Click("Да"); await Idle();
                var versionedId = manager.AllTitles.Single().Id;
                if (manager.ReadValue(versionedId) != "sample password" || manager.History(versionedId).Length != 2)
                    throw new Exception("History restore");
                Preview("entry-actions");
                if (Named("Связать").Parent != Named("Откатить к предыдущей версии").Parent ||
                    !Named("Связать").Classes.Contains("accent") || !Named("Откатить к предыдущей версии").Classes.Contains("danger"))
                    throw new Exception("Entry actions layout");
                Click("Откатить к предыдущей версии"); await Idle(); Click("Да"); await Idle();
                if (Field<TextBox>("Поиск записей").Text != "GitLab") throw new Exception("Restore reset search");
                Field<TextBox>("Поиск записей").Text = ""; await Idle();
                if (manager.ReadValue(versionedId) != "replacement" || manager.History(versionedId).Length != 3)
                    throw new Exception("Rollback not versioned");
                Click("Откатить к предыдущей версии"); await Idle(); Click("Да"); await Idle();
                await ViewOldVersion();
                Click("Удалить версию"); await Idle(); Click("Нет"); await Idle();
                if (manager.History(versionedId).Length != 4) throw new Exception("History cancel");
                Click("Текущая версия"); await Idle();
                Navigate("История изменений"); await Idle();
                Click("Очистить историю"); await Idle(); Click("Да"); await Idle();
                if (manager.History(versionedId).Length != 0) throw new Exception("History clear");
                Console.WriteLine("PASS: history mask, preview, restore, cancel deletion and clear");
                var copyButton = Field<Button>("Копировать · GitLab");
                if (Field<TextBox>("Пароль").InnerRightContent is not StackPanel { Children.Count: 2 } ||
                    Field<TextBox>("Логин").InnerRightContent is not StackPanel { Children.Count: 1 })
                    throw new Exception("Missing in-field actions");
                var point = copyButton.TranslatePoint(new Point(copyButton.Bounds.Width / 2, copyButton.Bounds.Height / 2), window)!.Value;
                int xy = (int)(point.X * window.RenderScaling) | ((int)(point.Y * window.RenderScaling) << 16);
                var handle = window.TryGetPlatformHandle()!.Handle;
                SendMessageW(handle, 0x0200, 0, xy); // Move over the row's copy icon.
                SendMessageW(handle, 0x0201, 1, xy); // Press and release on this test window only.
                SendMessageW(handle, 0x0202, 0, xy);
                await Task.Delay(150); await Idle();
                var copyMenu = (MenuFlyout)copyButton.ContextFlyout!;
                if (!copyMenu.IsOpen) throw new Exception("Copy button failed to open the menu");
                var labels = copyMenu.Items.OfType<MenuItem>().Select(m => m.Header).ToArray();
                if (!labels.Contains("Логин") || !labels.Contains("Пароль") || labels.Contains("Теги") || labels.Contains("Приватный ключ"))
                    throw new Exception("Wrong quick copy options");
                copyMenu.Hide(); await Idle();
                Navigate("Удалить · GitLab"); await Idle();
                Click("Отмена"); await Idle();
                if (manager.AllTitles.Length != 1) throw new Exception("Cancel deleted entry");
                Console.WriteLine("PASS: generator, fixed mask, reveal, row menu and delete cancellation");
                await NewEntry("SSH-ключ", "Сгенерировать · Ed25519", true);
                Preview("ssh-editor");
                if (!Field<Button>("Проекты").GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text == "Без проекта"))
                    throw new Exception("New entry should default to no project");
                await ChooseFilter("Проекты", "Work");
                if (manager.Details(manager.AllTitles.Single().Id).Tags != "prod, DevOps, api")
                    throw new Exception("Tag input, removal or normalization failed");
                Field<TextBox>("Название записи").Text = "Laptop";
                Field<TextBox>("Теги").Text = "PRO"; await Idle();
                Navigate("Добавить тег · prod"); await Idle();
                Field<TextBox>("Теги").Text = "ssh"; await Idle();
                for (var retry = 0; retry < 100 && string.IsNullOrEmpty(Field<TextBox>("Приватный ключ").Text); retry++) await Task.Delay(20);
                if (Field<TextBox>("Публичный ключ").Text?.StartsWith("ssh-ed25519 ") != true) throw new Exception("Missing SSH pair");
                if (!Field<ListBox>("Записи").IsEffectivelyVisible) throw new Exception("Missing wide catalog");
                window.Width = 1100; await Task.Delay(120);
                if (Field<ListBox>("Записи").IsEffectivelyVisible || string.IsNullOrEmpty(Field<TextBox>("Приватный ключ").Text))
                    throw new Exception("Narrow editor lost draft");
                Click("Сохранить и связать"); await Idle();
                if (!manager.ReadValue(manager.FindSecrets("Work", "Laptop").Single().Id, SecretField.Value)
                    .StartsWith("-----BEGIN OPENSSH PRIVATE KEY-----")) throw new Exception("Mask stored instead of key");
                if (manager.Related(manager.FindSecrets("Work", "Laptop").Single().Id).Single() !=
                    manager.FindSecrets("Work", "GitLab").Single().Id) throw new Exception("Missing SSH link");
                async Task Follow(string heading)
                {
                    if (!window.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text == heading))
                        throw new Exception("Missing relation heading: " + heading);
                    var target = window.GetVisualDescendants().OfType<HyperlinkButton>().Single(b => b != link);
                    target.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
                    await Idle();
                }
                async Task MouseHistory(bool forward)
                {
                    int button = forward ? 2 : 1;
                    SendMessageW(handle, 0x020B, (button << 16) | (forward ? 64 : 32), xy);
                    SendMessageW(handle, 0x020C, button << 16, xy);
                    await Idle();
                }
                await Follow("Родительские записи");
                if (window.GetVisualDescendants().OfType<Button>().Any(b =>
                    Avalonia.Automation.AutomationProperties.GetName(b) == "Назад"))
                    throw new Exception("Unexpected back arrow on linked entry");
                Preview("linked-card");
                await MouseHistory(false);
                if (Field<TextBox>("Название").Text != "Laptop") throw new Exception("Card back failed");
                await MouseHistory(true);
                if (Field<TextBox>("Название").Text != "GitLab") throw new Exception("Mouse forward failed");
                await MouseHistory(false);
                if (Field<TextBox>("Название").Text != "Laptop") throw new Exception("Mouse back failed");
                await Follow("Родительские записи");
                await Follow("Дочерние записи");
                Navigate("Skopka Studio · Главная"); await Idle();
                if (!window.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text == "Добро пожаловать в Skopka Studio"))
                    throw new Exception("Logo did not open Home");
                await MouseHistory(false);
                if (Field<TextBox>("Название").Text != "Laptop") throw new Exception("Mouse section back failed");
                Navigate("Изменить"); await Idle();
                Field<TextBox>("Название записи").Text = "draft";
                Navigate("Skopka Studio · Главная"); await Idle(); Click("Нет"); await Idle();
                if (Field<TextBox>("Название записи").Text != "draft") throw new Exception("Lost draft on logo click");
                Console.WriteLine("PASS: logo opens Home with history and discard confirmation");
                await MouseHistory(false); Click("Нет"); await Idle();
                if (Field<TextBox>("Название записи").Text != "draft") throw new Exception("Lost draft on mouse back");
                await MouseHistory(false); Click("Да"); await Idle();
                if (Field<TextBox>("Название").Text != "Laptop") throw new Exception("Editor back failed");
                Console.WriteLine("PASS: linked card without arrow, mouse history across sections and discard confirmation");
                Click("Связать"); await Idle();
                if (Active().GetVisualDescendants().OfType<RadioButton>().Single(b => Equals(b.Content, "Как дочернюю")).IsEnabled)
                    throw new Exception("Child allows nesting");
                Click("Отмена"); await Idle();
                var rows = Field<ListBox>("Записи");
                if (rows.IsEffectivelyVisible) throw new Exception("Narrow view did not replace list");
                Navigate("Закрыть карточку"); await Idle();
                if (!rows.IsEffectivelyVisible || rows.SelectedItem != null) throw new Exception("Narrow card did not close");
                Navigate("Мои секреты"); await Idle();
                rows = Field<ListBox>("Записи");
                if (rows.SelectedItem != null || !rows.IsEffectivelyVisible) throw new Exception("Unexpected initial selection");
                var tagMenu = (Flyout)Field<Button>("Фильтр по тегам").Flyout!;
                tagMenu.ShowAt(Field<Button>("Фильтр по тегам")); await Idle();
                var tagChecks = ((Control)tagMenu.Content!).GetVisualDescendants().OfType<CheckBox>().ToArray();
                CheckBox TagOption(string tag) => tagChecks.Single(o => Avalonia.Automation.AutomationProperties.GetName(o) == tag);
                TagOption("DevOps").IsChecked = true; await Idle();
                if (rows.ItemCount != 1) throw new Exception("Single tag filter failed");
                TagOption("ssh").IsChecked = true; await Idle();
                if (rows.ItemCount != 2) throw new Exception("Expected either selected tag");
                TagOption("prod").IsChecked = true; await Idle();
                if (rows.ItemCount != 2) throw new Exception("Shared tag duplicated results");
                tagMenu.Hide(); await Idle();
                Preview("tags-filter");
                Navigate("Удалить тег · DevOps"); await Idle();
                Navigate("Удалить тег · prod"); await Idle();
                if (rows.ItemCount != 1) throw new Exception("Remaining tag filter lost");
                Navigate("Удалить тег · ssh"); await Idle();
                if (rows.ItemCount != 2) throw new Exception("Removing tag filter failed");
                Console.WriteLine("PASS: tags, autocomplete, removal, OR filter and reset");
                rows.SelectedIndex = 0; await Idle();
                if (rows.IsEffectivelyVisible || Field<TextBox>("Название").Text != "GitLab")
                    throw new Exception("Narrow selected card failed");
                Preview("narrow-view");
                window.Width = 1500; await Task.Delay(150);
                if (!rows.IsEffectivelyVisible) throw new Exception("Wide view lost list");
                Navigate("Изменить"); await Idle();
                var draftName = Field<TextBox>("Название записи");
                var draftPassword = Field<TextBox>("Пароль");
                var savedPassword = manager.ReadValue(versionedId);
                draftName.Text = "draft name";
                draftPassword.Text = "unsaved test password";
                if (!rows.IsEffectivelyEnabled) throw new Exception("Editor blocked list");
                var draftFilter = Field<TextBox>("Поиск записей");
                draftFilter.Text = "Lap"; await Idle();
                if (rows.ItemCount != 1 || Active() != window) throw new Exception("Filtering affected draft");
                Preview("wide-draft");

                async Task AnswerDiscard(string answer)
                {
                    await Idle();
                    var prompt = Active();
                    if (prompt == window || prompt.Title != "Несохранённые изменения")
                        throw new Exception("Expected a discard confirmation");
                    Click(answer);
                    // A dispatcher pass alone does not guarantee completion of ShowDialog and RunAction.
                    for (int i = 0; i < 100 && (prompt.IsVisible || !rows.IsEffectivelyEnabled); i++)
                        await Task.Delay(20);
                    await Idle();
                    if (prompt.IsVisible || Active() != window || !rows.IsEffectivelyEnabled)
                        throw new Exception("Discard confirmation did not finish");
                }
                void CheckDraft(string step, string expectedName)
                {
                    if (!draftName.IsAttachedToVisualTree() || !draftPassword.IsAttachedToVisualTree() ||
                        Field<TextBox>("Название записи") != draftName || Field<TextBox>("Пароль") != draftPassword)
                        throw new Exception(step + ": editor closed or replaced");
                    if (draftName.Text != expectedName) throw new Exception(step + ": draft name changed");
                    if (draftPassword.Text != "unsaved test password") throw new Exception(step + ": draft password changed");
                    if (manager.ReadValue(versionedId) != savedPassword || manager.AllTitles.Any(t => t.Name == "draft name"))
                        throw new Exception(step + ": draft unexpectedly persisted");
                    if (draftFilter.Text != "Lap" || rows.ItemCount != 1) throw new Exception(step + ": filter changed");
                    if (rows.SelectedItem != null || rows.SelectedIndex != -1)
                        throw new Exception(step + ": editor intact, but a list row is selected");
                }
                rows.SelectedIndex = 0;
                await AnswerDiscard("Нет");
                CheckDraft("Declining navigation", "draft name");
                Navigate("Закрыть карточку");
                await AnswerDiscard("Нет");
                CheckDraft("Declining close", "draft name");
                draftName.Text = "GitLab";
                rows.SelectedIndex = 0;
                await AnswerDiscard("Нет");
                CheckDraft("Declining navigation with only a password change", "GitLab");
                draftName.Text = "draft name";
                rows.SelectedIndex = 0;
                await AnswerDiscard("Да");
                if (Field<TextBox>("Название").Text != "Laptop" || manager.AllTitles.Any(t => t.Name == "draft name") ||
                    manager.ReadValue(versionedId) != savedPassword)
                    throw new Exception("Switch did not discard draft");
                Console.WriteLine("PASS: declined navigation and close keep the same editor, draft name, password, filter and selection");
                Navigate("Закрыть карточку"); await Idle();
                if (rows.SelectedItem != null || !rows.IsEffectivelyVisible || Field<TextBox>("Поиск записей").Text != "Lap")
                    throw new Exception("Wide close lost list state");
                window.Width = 1100; await Task.Delay(120);
                Console.WriteLine("PASS: explicit selection, narrow card, wide editing, search, close and discard");
                Navigate("Экспорт"); await Idle();
                if (Active() == window || Active().Title != "Экспорт хранилища") throw new Exception("Expected modal export");
                if (Field<ToggleSwitch>("Включить историю изменений").IsChecked != false) throw new Exception("History export default");
                var selection = Field<ToggleSwitch>("Выбранные проекты");
                if (selection.IsChecked != false) throw new Exception("Export must default to all entries");
                selection.IsChecked = true; await Idle();
                var workOption = Field<CheckBox>("Work");
                if (!workOption.IsEffectivelyVisible || workOption.Content is not Grid projectRow ||
                    projectRow.Children[0] is not Border { Background: ISolidColorBrush })
                    throw new Exception("Missing export project color");
                var links = Field<ToggleSwitch>("Добавить связанные записи из других проектов (один уровень)");
                links.IsChecked = true;
                Preview("export");
                workOption.IsChecked = true;
                var exportFormat = Field<ComboBox>("Формат экспорта");
                exportFormat.SelectedIndex = (int)TransferFormat.Bitwarden;
                await Idle();
                var zipToggle = Field<ToggleSwitch>("Защитить ZIP-архив паролем");
                if (!zipToggle.IsEffectivelyVisible || zipToggle.IsChecked != true ||
                    Field<ToggleSwitch>("Включить историю изменений").IsEffectivelyVisible)
                    throw new Exception("External format protection");
                Preview("export-formats");
                exportFormat.SelectedIndex = (int)TransferFormat.KeePass; await Idle();
                if (zipToggle.IsEffectivelyVisible) throw new Exception("KDBX has native protection");
                exportFormat.SelectedIndex = (int)TransferFormat.Sops; await Idle();
                if (zipToggle.IsEffectivelyVisible || !Field<ComboBox>("Ключ age для шифрования").IsEffectivelyVisible)
                    throw new Exception("Missing SOPS key selection");
                Preview("export-sops");
                exportFormat.SelectedIndex = (int)TransferFormat.Env; await Idle();
                if (!zipToggle.IsEffectivelyVisible || zipToggle.IsChecked != true) throw new Exception("dotenv protection");
                zipToggle.IsChecked = false; await Idle();
                Click("Экспортировать…"); await Idle();
                var plaintext = desktop.Windows.Single(w => w.Title == "Экспорт без защиты");
                plaintext.GetVisualDescendants().OfType<Button>().Single(b => Equals(b.Content, "Нет"))
                    .RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
                await Idle();
                selection.IsChecked = false; await Idle();
                if (links.IsEffectivelyVisible || workOption.IsEffectivelyVisible) throw new Exception("Export toggle failed");
                Click("Отмена"); await Idle();
                Navigate("Импорт"); await Idle();
                if (Active() == window || !Active().GetVisualDescendants().OfType<RadioButton>().Any(b => Equals(b.Content, "Дополнить хранилище") && b.IsChecked == true))
                    throw new Exception("Unsafe import default");
                Click("Отмена"); await Idle();
                Console.WriteLine("PASS: account, one-level child and archive UI");
                var extra = Enumerable.Range(1, 21).Select(i => manager.AddSecret("Work", $"Test-{i:D2}", "temporary")).ToArray();
                Navigate("Мои секреты"); await Idle();
                var table = Field<ListBox>("Записи");
                if (table.ItemCount != 20) throw new Exception("Wrong default page size");
                Field<TextBox>("Поиск записей").Text = "Test-"; await Idle();
                Navigate("Следующая страница"); await Idle();
                table.SelectedIndex = 0; await Idle();
                Navigate("Изменить"); await Idle();
                Field<TextBox>("Заметка").Text = "Updated on page 2";
                Click("Сохранить запись"); await Idle();
                if (Field<TextBox>("Поиск записей").Text != "Test-" || Field<TextBlock>("Номер страницы").Text != "2" ||
                    table.ItemCount != 1 || table.SelectedItem is not ListBoxItem { Tag: SecretTitle { Name: "Test-21" } } ||
                    Field<TextBox>("Заметка").Text != "Updated on page 2")
                    throw new Exception("Save reset search, page or card");
                Navigate("Закрыть карточку"); await Idle();
                Field<TextBox>("Поиск записей").Text = ""; await Idle();
                Console.WriteLine("PASS: save keeps search, page and updated card");
                Navigate("Следующая страница"); await Idle();
                if (table.ItemCount != 3 || Field<TextBlock>("Номер страницы").Text != "2") throw new Exception("Wrong last page size");
                Navigate("Название"); await Idle();
                if (table.ItemCount != 20 || ((ListBoxItem)table.Items[0]!).Tag is not SecretTitle { Name: "Test-21" })
                    throw new Exception("Descending sort did not cover all pages");
                Navigate("Проект"); await Idle();
                Navigate("Тип"); await Idle();
                var perPage = Field<ComboBox>("Записей на странице");
                foreach (var count in new[] { 50, 100 })
                {
                    perPage.SelectedItem = count; await Idle();
                    if (table.ItemCount != 23) throw new Exception("Wrong page size after change");
                }
                perPage.SelectedItem = 20; await Idle();
                Navigate("Следующая страница"); await Idle();
                Field<TextBox>("Поиск записей").Text = "GitLab"; await Idle();
                if (table.ItemCount != 1 || Nav("Следующая страница").IsEnabled) throw new Exception("Filter did not reset paging");
                manager.AddSecret("Work", "Test-22", "temporary");
                Navigate("Мои секреты"); await Idle();
                table = Field<ListBox>("Записи");
                Field<TextBox>("Поиск записей").Text = "Test-"; await Idle();
                await ChooseFilter("Фильтр по проекту", "Work");
                await ChooseFilter("Фильтр по типу", "Токен / API-ключ");
                Field<CheckBox>("Включая связанные").IsChecked = true; await Idle();
                Navigate("Следующая страница"); await Idle();
                table.SelectedIndex = 0; await Idle();
                Navigate("Удалить · Test-22"); await Idle(); Click("Удалить"); await Idle();
                if (Field<TextBox>("Поиск записей").Text != "Test-" || Field<TextBlock>("Номер страницы").Text != "2" ||
                    table.ItemCount != 1 || table.SelectedItem is not ListBoxItem { Tag: SecretTitle { Name: "Test-21" } } ||
                    Field<CheckBox>("Включая связанные").IsChecked != true || Field<TextBox>("Название").Text != "Test-21")
                    throw new Exception("Row deletion lost page, filters or the other open card");
                Navigate("Удалить запись"); await Idle(); Click("Удалить"); await Idle();
                if (Field<TextBox>("Поиск записей").Text != "Test-" || Field<TextBlock>("Номер страницы").Text != "1" ||
                    table.ItemCount != 20 || table.SelectedItem != null || Nav("Следующая страница").IsEnabled)
                    throw new Exception("Card deletion did not clamp the page or close the card");
                Console.WriteLine("PASS: filtered row and card deletion, page clamping and selection");
                table.SelectedIndex = 0; await Idle();
                Click("Преобразовать в логин и пароль"); await Idle(); Click("Отмена"); await Idle();
                if (table.ItemCount != 20 || manager.History(extra[0].Id).Length != 0)
                    throw new Exception("Cancelled conversion changed the entry");
                Click("Преобразовать в логин и пароль"); await Idle(); Click("Преобразовать"); await Idle();
                if (table.ItemCount != 19 || table.SelectedItem != null || Field<TextBox>("Поиск записей").Text != "Test-")
                    throw new Exception("Conversion reset filters or left a stale card");
                await ChooseFilter("Фильтр по типу", "Логин и пароль");
                if (table.ItemCount != 20) throw new Exception("Converted login not found");
                table.SelectedIndex = 0; await Idle();
                Click("Преобразовать в токен / API-ключ"); await Idle(); Click("Преобразовать"); await Idle();
                if (table.SelectedItem is not ListBoxItem { Tag: SecretTitle { Kind: SecretKind.Token } } ||
                    Field<TextBox>("Токен / API-ключ").Text != "••••••••••••" || manager.ReadValue(extra[0].Id) != "temporary")
                    throw new Exception("Token round trip failed");
                Console.WriteLine("PASS: credential conversion, cancellation, type filter and masked card");
                foreach (var item in extra.Take(20)) manager.DeleteEntry(item.Id);
                Navigate("Мои секреты"); await Idle();
                Console.WriteLine("PASS: sorting, pagination, page sizes, search and modal transfers");
                var picker = Field<Button>("Выбор проекта");
                async Task ChooseProjectItem(string name)
                {
                    var menu = (MenuFlyout)picker.Flyout!;
                    menu.Items.OfType<MenuItem>().Single(i => Equals(i.Header, name) ||
                        Avalonia.Automation.AutomationProperties.GetName(i) == name)
                        .RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(MenuItem.ClickEvent));
                    await Idle();
                }
                bool ProjectNameOnly(string name)
                {
                    var item = ((MenuFlyout)picker.Flyout!).Items.OfType<MenuItem>().Single(i =>
                        Avalonia.Automation.AutomationProperties.GetName(i) == name);
                    var header = (Control)item.Header!;
                    return header.GetVisualDescendants().OfType<TextBlock>().Select(t => t.Text).SequenceEqual([name]);
                }
                if (!ProjectNameOnly("Work") || !ProjectNameOnly("Без проекта") || !ProjectNameOnly("Все проекты"))
                    throw new Exception("Unexpected project counters");
                var loginId = manager.FindSecrets("Work", "GitLab").Single().Id;
                var subset = manager.SaveProject(new StudioProject(Guid.Empty, "Subset", Color: "#5595E8") { Entries = [loginId] });
                var loose = manager.AddSecret("", "Unassigned token", "test-token");
                await ChooseProjectItem("Все проекты");
                async Task ChooseFilter(string name, string option)
                {
                    var trigger = Field<Button>(name);
                    var flyout = (Flyout)trigger.Flyout!;
                    flyout.ShowAt(trigger); await Idle();
                    var check = ((Control)flyout.Content!).GetVisualDescendants().OfType<CheckBox>().Single(c =>
                        Avalonia.Automation.AutomationProperties.GetName(c) == option);
                    check.IsChecked = check.IsChecked != true;
                    flyout.Hide(); await Idle();
                }
                void CheckSharedProject(params string[] expected)
                {
                    var row = Field<ListBox>("Записи").Items.OfType<ListBoxItem>()
                        .Single(r => r.Tag is SecretTitle t && t.Id == loginId);
                    var cell = ((Grid)row.Content!).Children[1];
                    var colors = expected.Select(n => Color.Parse(manager.Projects.Single(p => p.Name == n).Color)).ToArray();
                    if (expected.Length == 1)
                    {
                        if (cell is not TextBlock label || label.Text != expected[0] ||
                            row.BorderBrush is not ISolidColorBrush solid || solid.Color != colors[0])
                            throw new Exception("Incorrect single project name or stripe");
                        return;
                    }
                    if (cell is not Grid heading || ((TextBlock)heading.Children[0]).Text != expected[0] ||
                        ((TextBlock)heading.Children[1]).Text != "+" + (expected.Length - 1) ||
                        ToolTip.GetTip(cell) is not StackPanel tip || tip.Children.Count != expected.Length ||
                        row.BorderBrush is not LinearGradientBrush stripe || stripe.GradientStops.Count != expected.Length * 2)
                        throw new Exception("Shared project summary missing");
                    for (int i = 0; i < expected.Length; i++)
                    {
                        var line = (Grid)tip.Children[i];
                        var first = stripe.GradientStops[2 * i];
                        var last = stripe.GradientStops[2 * i + 1];
                        if (((TextBlock)line.Children[1]).Text != expected[i] ||
                            ((Border)line.Children[0]).Background is not ISolidColorBrush dot || dot.Color != colors[i] ||
                            first.Color != colors[i] || last.Color != colors[i] ||
                            first.Offset != (double)i / expected.Length || last.Offset != (double)(i + 1) / expected.Length)
                            throw new Exception("Shared project tooltip and stripe disagree");
                    }
                }
                CheckSharedProject("Work", "Subset");
                var sharedList = Field<ListBox>("Записи");
                sharedList.SelectedItem = sharedList.Items.OfType<ListBoxItem>().Single(i => i.Tag is SecretTitle t && t.Id == loginId);
                await Idle();
                Navigate("Изменить"); await Idle();
                var membershipsButton = Field<Button>("Проекты");
                var membershipsPopup = (Flyout)membershipsButton.Flyout!;
                membershipsPopup.ShowAt(membershipsButton); await Idle();
                var choices = (Control)membershipsPopup.Content!;
                var checks = choices.GetVisualDescendants().OfType<CheckBox>().ToArray();
                var membershipSearch = choices.GetVisualDescendants().OfType<TextBox>().Single();
                membershipSearch.Text = "bSe"; await Idle();
                if (checks.Count(c => c.IsChecked == true) != 2 || checks.Count(c => c.IsVisible) != 1)
                    throw new Exception("Project lookup lost a checked membership");
                checks.Single(c => c.IsVisible).IsChecked = false;
                membershipsPopup.Hide(); await Idle();
                Click("Сохранить запись"); await Idle();
                if (manager.Projects.Count(p => p.Entries.Contains(loginId)) != 1) throw new Exception("Remove secondary project");
                Navigate("Изменить"); await Idle();
                await ChooseFilter("Проекты", "Subset");
                Preview("multi-project");
                Click("Сохранить запись"); await Idle();
                Navigate("Закрыть карточку"); await Idle();
                CheckSharedProject("Work", "Subset");
                Console.WriteLine("PASS: search and update shared projects from secret editor");
                var filteredRows = Field<ListBox>("Записи");
                await ChooseFilter("Фильтр по проекту", "Subset");
                if (filteredRows.ItemCount != 1) throw new Exception("Secondary project membership not found");
                CheckSharedProject("Subset");
                Field<CheckBox>("Включая связанные").IsChecked = true; await Idle();
                if (filteredRows.ItemCount != 2) throw new Exception("Missing related entry");
                await ChooseFilter("Фильтр по проекту", "Без проекта");
                if (filteredRows.ItemCount != 3) throw new Exception("Project union failed");
                await ChooseFilter("Фильтр по типу", "SSH-ключ");
                if (filteredRows.ItemCount != 1) throw new Exception("Type filter on linked entries failed");
                await ChooseFilter("Фильтр по типу", "Логин и пароль");
                if (filteredRows.ItemCount != 2) throw new Exception("Type union failed");
                Preview("filters");
                filteredRows.SelectedItem = filteredRows.Items.OfType<ListBoxItem>().Single(i => i.Tag is SecretTitle t && t.Id == loginId);
                await Idle();
                Navigate("Изменить"); await Idle();
                Field<TextBox>("Теги").Text = "new-tag";
                Click("Сохранить запись"); await Idle();
                if (Field<ListBox>("Записи").ItemCount != 2 || Field<CheckBox>("Включая связанные").IsChecked != true)
                    throw new Exception("Save reset project, type or related filters");
                await ChooseFilter("Фильтр по тегам", "new-tag");
                if (filteredRows.ItemCount != 1) throw new Exception("New tag missing from filter");
                Navigate("Изменить"); await Idle();
                Field<TextBox>("Теги").GetVisualAncestors().OfType<StackPanel>().First()
                    .GetVisualDescendants().OfType<Button>().Single(b =>
                        Avalonia.Automation.AutomationProperties.GetName(b) == "Удалить тег · new-tag")
                    .RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
                await Idle();
                Click("Сохранить запись"); await Idle();
                if (Field<ListBox>("Записи").ItemCount != 0) throw new Exception("Removed tag still matched or filter lost");
                await ChooseFilter("Фильтр по тегам", "new-tag");
                if (filteredRows.ItemCount != 2) throw new Exception("Cannot clear an unmatched tag filter");
                Console.WriteLine("PASS: save refreshes tags and retains combined filters");
                Field<CheckBox>("Избранное").IsChecked = true; await Idle();
                if (filteredRows.ItemCount != 0) throw new Exception("Favorites filter ignored");
                await ChooseProjectItem("Subset");
                if (Field<Button>("Фильтр по проекту").IsEnabled || Field<ListBox>("Записи").ItemCount != 1)
                    throw new Exception("Global project did not lock table filter");
                CheckSharedProject("Subset");
                Field<CheckBox>("Включая связанные").IsChecked = true; await Idle();
                if (Field<ListBox>("Записи").ItemCount != 2 || manager.CurrentProject?.Id != subset.Id)
                    throw new Exception("Linked records changed global selection");
                Field<ListBox>("Записи").SelectedIndex = 0; await Idle();
                Navigate("Закрыть карточку"); await Idle();
                Field<CheckBox>("Включая связанные").IsChecked = false; await Idle();
                Field<TextBox>("Поиск записей").Text = "GitLab"; await Idle();
                Field<ListBox>("Записи").SelectedIndex = 0; await Idle();
                Navigate("Изменить"); await Idle();
                await ChooseFilter("Проекты", "Subset");
                Click("Сохранить запись"); await Idle();
                if (manager.CurrentProject?.Id != subset.Id || manager.CurrentProject.Entries.Contains(loginId) ||
                    !manager.Projects.Single(p => p.Name == "Work").Entries.Contains(loginId) ||
                    Field<ListBox>("Записи").ItemCount != 0 || Field<TextBox>("Поиск записей").Text != "GitLab" ||
                    window.GetVisualDescendants().OfType<Button>().Any(b => Avalonia.Automation.AutomationProperties.GetName(b) == "Закрыть карточку"))
                    throw new Exception("Moving an entry switched project or kept a stale row or card");
                Console.WriteLine("PASS: moving an entry out of the selected project preserves project and search");
                await ChooseProjectItem("Все проекты");
                manager.DeleteEntry(loose.Id);
                manager.DeleteProject(subset.Id);
                Navigate("Мои секреты"); await Idle();
                Console.WriteLine("PASS: multi-select projects, types, linked records, favorites and global project");
                await ChooseProjectItem("Без проекта");
                if (manager.CurrentProject?.Id != Guid.Empty || manager.FindSecrets(null, "").Length != 0)
                    throw new Exception("No project menu failed");
                var original = Nav("Добавить запись");
                await ChooseProjectItem("Создать проект");
                if (Active() == window || !Field<TextBox>("Название проекта").IsFocused) throw new Exception("Missing project dialog focus");
                if (!manager.IsOpen || Active().GetVisualDescendants().OfType<CheckBox>().Any(c => c.Tag is Guid))
                    throw new Exception("New project should not list existing secrets");
                Click("Отмена"); await Idle();
                await ChooseProjectItem("Создать проект");
                Field<TextBox>("Название проекта").Text = "Work";
                var projectForm = Active();
                Click("Отмена"); await Idle();
                var nested = desktop.Windows.Single(w => w.Owner == projectForm);
                nested.GetVisualDescendants().OfType<Button>().Single(b => Equals(b.Content, "Нет"))
                    .RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
                await Idle();
                if (Active() != projectForm || Field<TextBox>("Название проекта").Text != "Work")
                    throw new Exception("Project changes lost on cancel");
                Click("Сохранить"); await Idle();
                if (Active() == window) throw new Exception("Duplicate project accepted");
                var projectError = projectForm.GetVisualDescendants().OfType<TextBlock>()
                    .Single(t => t.Text == "Проект с таким названием уже существует.");
                var projectTheme = projectForm.RequestedThemeVariant;
                foreach (var (theme, color) in new[] { (ThemeVariant.Light, "#B32630"), (ThemeVariant.Dark, "#FF928A") })
                {
                    projectForm.RequestedThemeVariant = theme;
                    await Idle();
                    if (!projectError.IsEffectivelyVisible || projectError.Foreground is not ISolidColorBrush brush ||
                        brush.Color != Color.Parse(color)) throw new Exception("Project error color " + theme);
                }
                projectForm.RequestedThemeVariant = projectTheme;
                Field<TextBox>("Название проекта").Text = "Team";
                Field<TextBox>("Описание").Text = "Shared project";
                Field<Button>("Цвет #5595E8").RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
                Click("Сохранить"); await Idle();
                if (manager.CurrentProject?.Id != Guid.Empty || original != Nav("Добавить запись")) throw new Exception("Project creation changed page");
                var catalogPath = Path.Combine(directory.FullName, "projects.json");
                var catalogBefore = File.ReadAllBytes(catalogPath);
                using (File.OpenRead(catalogPath))
                {
                    await ChooseProjectItem("Team");
                    if (Active() == window || !Active().GetVisualDescendants().OfType<TextBlock>().Any(t =>
                        t.IsEffectivelyVisible && t.Classes.Contains("error") &&
                        t.Text?.StartsWith("Не удалось сохранить выбор проекта.") == true))
                        throw new Exception("Project selection failure not shown");
                    Click("Закрыть"); await Idle();
                }
                if (manager.CurrentProject?.Id != Guid.Empty || !catalogBefore.SequenceEqual(File.ReadAllBytes(catalogPath)))
                    throw new Exception("Failed selection changed the active project");
                Console.WriteLine("PASS: failed project switch shows an error and preserves the previous selection");
                await ChooseProjectItem("Team");
                if (manager.CurrentProject?.Color != "#5595E8") throw new Exception("Project creation failed");
                Navigate("Мои секреты"); await Idle();
                await NewEntry("Токен / API-ключ");
                if (!Field<Button>("Проекты").GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text == "Team"))
                    throw new Exception("Project not preselected");
                Field<TextBox>("Название записи").Text = "Temporary";
                Field<TextBox>("Название записи").Text = "";
                Click("Отмена"); await Idle();
                if (Active() != window) throw new Exception("Reverted form asked for confirmation");
                await NewEntry("Токен / API-ключ");
                Field<TextBox>("Название записи").Text = "Unsaved";
                await ChooseProjectItem("Work");
                Click("Нет"); await Idle();
                if (manager.CurrentProject?.Name != "Team") throw new Exception("Project switch ignored no");
                Click("Отмена"); await Idle();
                Click("Да"); await Idle();
                if (manager.AllTitles.Any(t => t.Name == "Unsaved")) throw new Exception("Discard saved the draft");
                Console.WriteLine("PASS: unsaved edits, cancel, close, navigation and project switching");
                await ChooseProjectItem("Управление проектами");
                window.GetVisualDescendants().OfType<Button>().First(b => Equals(b.Content, "Изменить"))
                    .RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
                await Idle();
                var editingProject = manager.Projects.Single(p => p.Name == Field<TextBox>("Название проекта").Text);
                var member = Active().GetVisualDescendants().OfType<CheckBox>().Single(c => Equals(c.Tag, loginId));
                if (member.IsChecked != editingProject.Entries.Contains(loginId)) throw new Exception("Project membership mismatch");
                Click("Отмена"); await Idle();
                Navigate("Мои секреты"); await Idle();
                Console.WriteLine("PASS: project creation omits secrets, edit shows current membership");
                await ChooseProjectItem("Work");
                if (manager.CurrentProject?.Name != "Work" || manager.FindSecrets(null, "").Length != 2)
                    throw new Exception("Project selector failed");
                Navigate("Главная"); await Idle();
                if (!window.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text == "Work") ||
                    manager.CurrentProject?.Name != "Work") throw new Exception("Navigation lost project");
                full.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent)); await Idle();
                if (!ProjectNameOnly("Work") || !ProjectNameOnly("Без проекта") || !picker.IsVisible || picker.Flyout == null || !window.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text == "Work"))
                    throw new Exception("Locked UI hid the public project");
                await ChooseProjectItem("Управление проектами");
                Field<TextBox>("Найти проект").Text = "Work"; await Idle();
                Click("Создать проект"); await Idle();
                if (Active().GetVisualDescendants().OfType<CheckBox>().Any(c => c.Content?.ToString()?.Contains("GitLab") == true))
                    throw new Exception("Locked project exposed secret names");
                if (Active().GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text?.Contains("изменить состав секретов") == true))
                    throw new Exception("New project asked to unlock secrets");
                Field<TextBox>("Название проекта").Text = "Offline";
                Click("Сохранить"); await Idle();
                if (Field<TextBox>("Найти проект").Text != "Work") throw new Exception("Project save reset search");
                Field<TextBox>("Найти проект").Text = ""; await Idle();
                if (manager.IsOpen || manager.CurrentProject?.Name != "Work" || !manager.Projects.Any(p => p.Name == "Offline"))
                    throw new Exception("Locked project creation failed");
                async Task Trash()
                {
                    var menu = (MenuFlyout)picker.Flyout!;
                    menu.ShowAt(picker); await Idle();
                    var item = menu.Items.OfType<MenuItem>().Single(i => Avalonia.Automation.AutomationProperties.GetName(i) == "Team");
                    ((Grid)item.Header!).Children.OfType<Button>().Single().RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
                    await Idle();
                    if (Active() == window || manager.CurrentProject?.Name != "Work") throw new Exception("Trash selected project");
                }
                await Trash();
                const string confirmationLabel = "Для подтверждения введите название проекта «Team»";
                var prompt = Active().GetVisualDescendants().OfType<SelectableTextBlock>().Single(t => t.Text == confirmationLabel);
                prompt.SelectionStart = confirmationLabel.IndexOf("Team", StringComparison.Ordinal);
                prompt.SelectionEnd = prompt.SelectionStart + 4;
                if (!prompt.CanCopy || prompt.SelectedText != "Team") throw new Exception("Cannot copy the exact project name");
                var confirmName = Field<TextBox>(confirmationLabel);
                var transfer = Active().GetVisualDescendants().OfType<CheckBox>().Single(c => Equals(c.Content, "Перенести содержимое"));
                if (!confirmName.IsFocused || Named("Удалить").IsEnabled || transfer.IsChecked != true)
                    throw new Exception("Unsafe deletion defaults");
                confirmName.Text = "team"; await Idle();
                if (Named("Удалить").IsEnabled) throw new Exception("Case mismatch accepted");
                confirmName.Text = "Team"; await Idle();
                if (!Named("Удалить").IsEnabled) throw new Exception("Correct name rejected");
                transfer.IsChecked = false; await Idle();
                if (Named("Удалить").IsEnabled || !Field<TextBox>("Мастер-пароль контейнера").IsEffectivelyVisible ||
                    Field<ComboBox>("Перенести секреты и пути к файлам в").IsEffectivelyVisible)
                    throw new Exception("Unsafe content removal");
                Click("Отмена"); await Idle();
                await Trash();
                Field<TextBox>(confirmationLabel).Text = "Team"; await Idle();
                var target = Field<ComboBox>("Перенести секреты и пути к файлам в");
                target.SelectedItem = target.Items.OfType<StudioProject>().Single(p => p.Name == "Offline");
                await Idle();
                var transferPassword = Field<TextBox>("Мастер-пароль контейнера");
                if (!transferPassword.IsFocused) throw new Exception("Missing transfer password focus");
                transferPassword.Text = "wrong";
                Click("Удалить"); await Idle();
                if (Active() == window || !manager.Projects.Any(p => p.Name == "Team")) throw new Exception("Wrong password deleted project");
                transferPassword.Text = "disposable test password";
                Click("Удалить"); await Idle();
                if (manager.IsOpen || manager.Projects.Any(p => p.Name == "Team")) throw new Exception("Locked deletion failed");
                Click("Все проекты"); await Idle();
                manager.Unlock("disposable test password");
                Console.WriteLine("PASS: project picker, new entry default and lock privacy");
                manager.SetUsePinForSecrets(true);
                Navigate("Настройки");
                Click("Изменить мастер-пароль"); await Idle(); Click("Подтверждаю"); await Idle();
                var credentials = Active().GetVisualDescendants().OfType<TextBox>().ToArray();
                if (credentials.Length != 3 || !credentials[0].IsFocused) throw new Exception("Missing password change inputs");
                credentials[0].Text = "wrong password";
                credentials[1].Text = credentials[2].Text = "changed test password";
                Click("Сохранить"); await Idle();
                if (Active() == window) throw new Exception("Wrong current password accepted");
                credentials[0].Text = "disposable test password";
                Click("Сохранить"); await Idle();
                if (Active() != window || !manager.UsePinForSecrets) throw new Exception("Password change failed");
                manager.ChangeMasterPassword("changed test password", "disposable test password");
                Console.WriteLine("PASS: master password dialog, confirmation and PIN retention");
                void TogglePin() => Switch("PIN приложения").IsChecked = !manager.HasPin;
                foreach (var name in new[] { "Изменить PIN", "Отключить PIN" })
                {
                    if (name == "Изменить PIN") { Click(name); Click("Подтверждаю"); await Idle(); } else TogglePin();
                    if (!Active().GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text == "Текущий PIN"))
                        throw new Exception("Missing current PIN input");
                    Click("Отмена");
                    await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
                }
                Click("Изменить PIN"); Click("Подтверждаю"); await Idle();
                var change = Active();
                var oldPin = change.GetVisualDescendants().OfType<TextBox>().Single();
                oldPin.Text = "999999"; Click("Далее"); await Idle();
                if (Active() != change || !string.IsNullOrEmpty(oldPin.Text)) throw new Exception("Wrong PIN started setup");
                oldPin.Text = "012345"; Click("Далее"); await Idle();
                if (Active() == change || Active() == window) throw new Exception("New PIN step missing");
                var newPin = Active().GetVisualDescendants().OfType<TextBox>().Single();
                newPin.Text = "5820"; Click("Далее");
                newPin.Text = "5820"; Click("Сохранить PIN"); await Idle();
                manager.ConfirmStudioPin("5820");
                if (!manager.UsePinForSecrets) throw new Exception("Changing PIN disabled vault PIN");
                Console.WriteLine("PASS: standalone current PIN dialog before changing PIN");
                TogglePin();
                await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
                var currentPin = Active().GetVisualDescendants().OfType<TextBox>().Single();
                if (Active() == window || !currentPin.IsFocused) throw new Exception("Missing modal PIN focus");
                currentPin.Text = "5820";
                await Idle();
                Preview("settings-pin");
                Click("Отключить PIN");
                await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
                if (Switch("Windows Hello").IsEnabled) throw new Exception("Hello enabled before PIN setup");
                TogglePin();
                Click("Отмена"); await Idle();
                if (manager.HasPin) throw new Exception("Cancelled TPM warning enabled PIN");
                TogglePin(); Click("Подтверждаю"); await Idle();
                var modal = Active();
                if (modal == window) throw new Exception("Missing owned PIN dialog");
                var input = modal.GetVisualDescendants().OfType<TextBox>().Single();
                if (input.MaxLength != 8 || modal.GetVisualDescendants().OfType<RadioButton>().Any() ||
                    !modal.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text == "От 4 до 8 цифр"))
                    throw new Exception("Unexpected PIN setup options");
                Preview("pin-setup");
                input.Text = "123"; Click("Далее");
                if (!modal.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text == "Введите PIN от 4 до 8 цифр."))
                    throw new Exception("Missing PIN length error");
                input.Text = "01234567"; Click("Далее");
                input.Text = "1111"; Click("Включить PIN");
                if (manager.HasPin) throw new Exception("Confirmation mismatch accepted");
                input.Text = "0421"; Click("Далее");
                input.Text = "0421"; Click("Включить PIN");
                await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
                if (Active() != window || !manager.HasPin) throw new Exception("Modal setup failed");
                if (await WindowsHello.UnavailableReason() == null)
                {
                    for (int i = 0; i < 50 && !Switch("Windows Hello").IsEnabled; i++) await Task.Delay(20);
                    if (!Switch("Windows Hello").IsEnabled) throw new Exception("Hello button stayed disabled");
                    var hello = Switch("Windows Hello");
                    hello.IsChecked = true; await Idle();
                    if (Active().Owner != window || !Active().GetVisualDescendants().OfType<TextBox>().Single().IsFocused)
                        throw new Exception("Hello settings did not open a PIN prompt");
                    Click("Отмена"); await Idle();
                    if (Active() != window || manager.HelloEnabled || Switch("Windows Hello") != hello)
                        throw new Exception("Hello cancellation changed settings or replaced the page");
                }
                manager.Lock();
                settings.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
                Click("Экспорт"); await Idle();
                if (Active().Title != "Открыть контейнер") throw new Exception("Missing export password prompt");
                Click("Отмена"); await Idle();
                if (manager.IsOpen || Active() != window) throw new Exception("Cancelled export opened vault");
                Click("Импорт"); await Idle();
                Field<TextBox>("Мастер-пароль контейнера").Text = "disposable test password";
                Click("Открыть"); await Idle();
                if (!manager.IsOpen || Active() == window || Active().Title != "Импорт хранилища")
                    throw new Exception("Password did not continue import");
                Click("Отмена"); await Idle();
                full.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent)); await Idle();
                const string secretPin = "Использовать PIN для разблокировки";
                Switch(secretPin).IsChecked = true;
                await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
                var password = Active().GetVisualDescendants().OfType<TextBox>().Single();
                if (Active() == window || !password.IsFocused) throw new Exception("Missing modal password focus");
                password.Text = "wrong password"; Click("Включить");
                if (manager.IsOpen || Active() == window) throw new Exception("Incorrect password accepted");
                Click("Отмена");
                await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
                if (Switch(secretPin).IsChecked != false) throw new Exception("Cancelled enable changed the switch");
                Switch(secretPin).IsChecked = true;
                Active().GetVisualDescendants().OfType<TextBox>().Single().Text = "disposable test password";
                Click("Включить");
                await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
                if (!manager.UsePinForSecrets || Switch(secretPin).IsChecked != true || Active() != window)
                    throw new Exception("PIN option was not applied after authentication");
                Console.WriteLine("PASS: PIN wizard, mismatch, 4-digit confirmation, Windows Hello option");
                quick.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
                if (!manager.ScreenLocked || Switch(secretPin).IsChecked != true)
                    throw new Exception("Quick lock hid the configured PIN setting");
                if (!manager.ScreenLocked || !settings.IsEnabled || quick.IsEnabled || !full.IsEnabled)
                    throw new Exception("Unexpected toolbar state after quick lock");
                Click("Экспорт"); await Idle();
                if (Active().Title != "Перенос хранилища") throw new Exception("Missing export PIN prompt");
                Field<TextBox>("Введите PIN для разблокировки").Text = "0421"; await Idle();
                if (manager.IsOpen) throw new Exception("PIN verified before submission");
                Click("Разблокировать"); await Idle();
                if (!manager.IsOpen || Active() == window || Active().Title != "Экспорт хранилища")
                    throw new Exception("PIN did not continue export");
                Click("Отмена"); await Idle();
                quick.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent)); await Idle();
                Console.WriteLine("PASS: locked transfer, cancellation, master password import and PIN export");
                Navigate("Главная");
                if (!window.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text == "Добро пожаловать в Skopka Studio"))
                    throw new Exception("Home unavailable after locking secrets");
                Navigate("Мои секреты");
                if (!window.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text == "Секреты заблокированы") || manager.IsOpen)
                    throw new Exception("Secrets should require authentication");
                await Idle();
                if (Active() != window) throw new Exception("Navigation opened PIN automatically");
                window.Width = 1500; await Task.Delay(150);
                var lockedCard = window.GetVisualDescendants().OfType<TextBlock>()
                    .Single(t => t.Text == "Секреты заблокированы").GetVisualAncestors().OfType<Border>().First();
                for (int i = 0; i < 80 && Math.Abs(lockedCard.Bounds.Width - 840) > 1; i++) await Task.Delay(25);
                if (Math.Abs(lockedCard.Bounds.Width - 840) > 1)
                    throw new Exception($"Locked container width {lockedCard.Bounds.Width} at {window.Bounds.Width}");
                Preview("locked-container");
                window.Width = 1100; await Task.Delay(120);
                Click("Сбросить"); await Idle(); Click("Отмена"); await Idle();
                if (!manager.ScreenLocked) throw new Exception("Cancelled reset discarded PIN session");
                Click("Разблокировать"); await Idle();
                if (Named("Ввести мастер-пароль").Flyout != null) throw new Exception("Hello offered before enrollment");
                Click("Ввести мастер-пароль"); await Idle();
                if (Active().Title != "Открыть контейнер") throw new Exception("Missing alternative master password dialog");
                Click("Отмена"); await Idle();
                Click("Разблокировать"); await Idle();
                if (Active() == window || !Active().GetVisualDescendants().OfType<TextBox>().Single().IsFocused)
                    throw new Exception("Missing modal PIN focus on entry");
                Click("Отмена"); await Idle();
                if (manager.IsOpen) throw new Exception("Cancel unlocked secrets");
                foreach (var destination in new[] { "Конфигурация", "Мои секреты" })
                {
                    Navigate(destination); await Idle();
                    if (Active() != window) throw new Exception("Unexpected automatic dialog");
                    if (destination == "Конфигурация")
                    {
                        await Task.Delay(350);
                        if (manager.IsOpen || window.GetVisualDescendants().OfType<TextBox>().Any(b =>
                            b.Text?.Contains("demo") == true || b.Text?.Contains("database") == true))
                            throw new Exception("Clean configuration still visible on lock");
                    }
                    Click("Разблокировать"); await Idle();
                    var dialog = Active();
                    var entry = dialog.GetVisualDescendants().OfType<TextBox>().Single();
                    if (dialog == window || !entry.IsFocused) throw new Exception("Missing PIN dialog");
                    string expected = destination == "Конфигурация" ? "0421" : "01234567";
                    entry.Text = expected[..^1]; await Idle();
                    var dots = new string('●', expected.Length - 1);
                    if (manager.IsOpen || !dialog.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text == dots))
                        throw new Exception("Partial PIN did not match the dot indicator");
                    foreach (var wrong in new[] { "9999", "99999999" })
                    {
                        entry.Text = wrong; await Idle();
                        if (entry.Text != wrong || manager.AttemptsLeft != 5) throw new Exception("Premature PIN rejection");
                    }
                    entry.Text = "9999"; await Idle();
                    Click("Разблокировать"); await Idle();
                    if (manager.AttemptsLeft != 4 || !string.IsNullOrEmpty(entry.Text)) throw new Exception("Incorrect PIN retry state");
                    if (manager.IsOpen || Active() != dialog || !entry.IsFocused) throw new Exception("Incorrect PIN accepted");
                    entry.Text = expected; await Idle();
                    if (manager.IsOpen || Active() != dialog) throw new Exception("PIN accepted before Enter");
                    entry.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Enter });
                    await Idle();
                    if (destination == "Конфигурация")
                    {
                        await Task.Delay(450);
                        Field<TextBox>("Поиск").Text = "database.username"; await Idle();
                        if (Field<TextBox>("Значение JSON").Text != "demo")
                            throw new Exception("Clean configuration did not reload after authentication");
                        Field<TextBox>("Поиск").Text = "database.password"; await Idle();
                        if (Field<TextBox>("Значение JSON").Text != "••••••••")
                            throw new Exception("Reload exposed encrypted field");
                    }
                    bool correctSection = destination == "Конфигурация" ? Nav("Новая вкладка").IsEffectivelyVisible :
                        window.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text == "Мои секреты" && t.FontSize == 32);
                    if (!manager.IsOpen || Active() != window || !correctSection) throw new Exception("Wrong destination after PIN unlock");
                    manager.UpdatePin(expected, destination == "Конфигурация" ? "01234567" : "0421");
                    quick.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
                }
                full.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
                if (manager.ScreenLocked || manager.IsOpen || full.IsEnabled || manager.Resume("012345"))
                    throw new Exception("Full lock did not end session");
                settings.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
                var language = Field<ComboBox>("Язык");
                if (Switch(secretPin).IsChecked != true || manager.IsOpen)
                    throw new Exception("Full lock lost the PIN setting");
                language.SelectedIndex = 1;
                if (FooterTool("Settings") != settings || File.ReadAllText(Path.Combine(directory.FullName, "language.txt")) != "en")
                    throw new Exception("Language change was not applied or persisted");
                var modeButton = Nav("Sidebar mode");
                var icons = new HashSet<Rect>();
                await Idle();
                var pickerTop = picker.TranslatePoint(default, window)!.Value.Y;
                foreach (var stored in new[] { "Hover", "Compact", "Expanded" })
                {
                    modeButton.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
                    if (File.ReadAllText(Path.Combine(directory.FullName, "sidebar-mode.txt")) != stored ||
                        !icons.Add(modeButton.GetVisualDescendants().OfType<PathIcon>().Single().Data!.Bounds))
                        throw new Exception("Sidebar mode or icon did not cycle");
                    if (stored == "Compact" && (quick.Parent is not StackPanel strip || strip.Orientation != Avalonia.Layout.Orientation.Vertical
                        || !full.IsVisible || !link.IsVisible || !Equals(link.Content, DateTime.Now.Year.ToString())))
                        throw new Exception("Incorrect compact sidebar footer");
                    var caption = ((StackPanel)modeButton.Content!).Children.OfType<TextBlock>().Single();
                    var shell = (Grid)window.Content!;
                    var rail = shell.Children.OfType<Border>().Single();
                    if (shell.ColumnDefinitions[0].Width.Value != (stored == "Expanded" ? 212 : 60) ||
                        Grid.GetColumnSpan(rail) != 2 || rail.ZIndex <= 0 ||
                        caption.VerticalAlignment != Avalonia.Layout.VerticalAlignment.Center ||
                        (stored == "Hover" && caption.Text != "Unpinned"))
                        throw new Exception("Sidebar overlay or caption layout failed");
                    await Idle();
                    if (Math.Abs(picker.TranslatePoint(default, window)!.Value.Y - pickerTop) > 1)
                        throw new Exception("Picker moved vertically when the sidebar changed width");
                    if (stored == "Hover")
                    {
                        picker.Flyout!.ShowAt(picker);
                        await Idle();
                        if (!picker.Flyout.IsOpen || rail.Width != 212 || shell.ColumnDefinitions[0].Width.Value != 60)
                            throw new Exception("Project menu failed to hold the sidebar open");
                        picker.Flyout.Hide();
                        await Idle();
                        if (!rail.IsPointerOver && rail.Width != 60) throw new Exception("Sidebar stayed open after dismissal");
                    }
                    if (stored == "Compact" && (picker.Content is not Grid row ||
                        !row.Children.OfType<Border>().Single().IsVisible || !row.Children.OfType<PathIcon>().Single().IsVisible))
                        throw new Exception("Compact picker must show a square and arrow");
                    if (stored == "Compact" && caption.IsVisible) throw new Exception("Compact mode caption is visible");
                    if (stored == "Expanded" && (!caption.IsVisible || caption.Text != "Pinned"
                        || !Equals(link.Content, $"© {DateTime.Now.Year} Dev by SKOPka")))
                        throw new Exception("Missing expanded sidebar caption or copyright");
                }
                var sops = window.GetVisualDescendants().OfType<Button>().Single(b =>
                    Avalonia.Automation.AutomationProperties.GetName(b) == "My secrets");
                sops.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
                Click("Unlock");
                await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
                var master = Active().GetVisualDescendants().OfType<TextBox>().Single();
                if (Active() == window || !master.IsFocused) throw new Exception("Missing modal vault focus");
                master.Text = "disposable test password"; Click("Open");
                await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
                if (!manager.IsOpen || Active() != window ||
                    !window.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text == "My secrets"))
                    throw new Exception("Vault did not open the SOPS workspace");
                Console.WriteLine("PASS: settings, screen lock and full lock tools");
                var hwnd = window.TryGetPlatformHandle()!.Handle;
                SendMessageW(hwnd, 0x02B1, 7, 0);
                if (!manager.ScreenLocked || manager.IsOpen) throw new Exception("Windows notification did not lock UI");
                SendMessageW(hwnd, 0x02B1, 8, 0);
                if (!manager.ScreenLocked || !manager.Resume("0421")) throw new Exception("Unexpected automatic resume");
                full.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
                Click("Reset"); await Idle(); Click("I confirm"); await Idle();
                var replacement = Active().GetVisualDescendants().OfType<TextBox>().ToArray();
                var consent = Active().GetVisualDescendants().OfType<CheckBox>().Single();
                if (!replacement[0].IsFocused || Named("Overwrite vault").IsEnabled)
                    throw new Exception("Missing overwrite focus or confirmation");
                Click("Cancel"); await Idle();
                Click("Unlock"); await Idle();
                Active().GetVisualDescendants().OfType<TextBox>().Single().Text = "disposable test password";
                Click("Open"); await Idle();
                if (!manager.IsOpen) throw new Exception("Cancelled overwrite changed the vault");
                var previousPassword = "disposable test password";
                foreach (var newPassword in new[] { "replacement password", "second replacement password" })
                {
                    Navigate("My secrets");
                    full.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
                    Click("Reset"); await Idle(); Click("I confirm"); await Idle();
                    replacement = Active().GetVisualDescendants().OfType<TextBox>().ToArray();
                    replacement[0].Text = replacement[1].Text = newPassword;
                    Active().GetVisualDescendants().OfType<CheckBox>().Single().IsChecked = true;
                    Click("Overwrite vault"); await Idle();
                    Navigate("Settings");
                    Switch("Use PIN to unlock secrets").IsChecked = true; await Idle();
                    if (Active() == window || manager.UsePinForSecrets) throw new Exception("Missing password confirmation after reset");
                    var confirmation = Active().GetVisualDescendants().OfType<TextBox>().Single();
                    confirmation.Text = previousPassword; Click("Enable"); await Idle();
                    if (Active() == window || manager.UsePinForSecrets) throw new Exception("Previous master password accepted");
                    confirmation.Text = newPassword; Click("Enable"); await Idle();
                    if (Active() != window || !manager.UsePinForSecrets) throw new Exception("New password did not enable PIN");
                    previousPassword = newPassword;
                }
                Console.WriteLine("PASS: master password required after two consecutive vault resets");
                Console.WriteLine("PASS: Windows lock notification, unlock notification, PIN resume");
            }
            finally { window.Close(); manager.Dispose(); directory.Delete(true); }
        });
        base.OnFrameworkInitializationCompleted();
    }

    private static async Task CheckHelp(IClassicDesktopStyleApplicationLifetime desktop, StudioWindow window)
    {
        foreach (bool english in new[] { false, true })
        {
            Ui.English = english;
            window.RequestedThemeVariant = english ? ThemeVariant.Light : ThemeVariant.Dark;
            window.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.F1 });
            await Task.Delay(300);
            var dialog = desktop.Windows.Single(w => w.Owner == window);
            var menu = dialog.GetVisualDescendants().OfType<ListBox>().Single();
            var page = dialog.GetVisualDescendants().OfType<ScrollViewer>().Single(v => v.Classes.Contains("helpPane"));
            var docs = dialog.GetVisualDescendants().OfType<HyperlinkButton>().Single();
            var bar = page.GetVisualDescendants().OfType<Avalonia.Controls.Primitives.ScrollBar>()
                .Single(b => b.Orientation == Avalonia.Layout.Orientation.Vertical);
            void Preview(string suffix)
            {
                if (Environment.GetEnvironmentVariable("STUDIO_TEST_PREVIEW") != "1") return;
                var visual = (Control)dialog.Content!;
                using var image = new Avalonia.Media.Imaging.RenderTargetBitmap(PixelSize.FromSize(visual.Bounds.Size, 1));
                image.Render(visual);
                image.Save(Path.Combine(AppContext.BaseDirectory, $"help-{(english ? "en" : "ru")}-{suffix}.png"));
            }
            Preview("keys");
            if (menu.SelectedIndex != 0 || !bar.IsVisible || docs.NavigateUri?.AbsolutePath != (english ? "/en/docs/" : "/docs/") ||
                bar.TranslatePoint(default, dialog)!.Value.X + bar.Bounds.Width < dialog.Bounds.Width - 2)
                throw new Exception($"Help navigation or scrollbar position: {bar.Bounds} on {dialog.Bounds}");
            var grip = bar.GetVisualDescendants().OfType<Border>().Single(c => c.Name == "HelpGrip");
            var key = page.GetVisualDescendants().OfType<TextBlock>().Single(t => t.Text == "Ctrl+C");
            if (key.TranslatePoint(default, dialog)!.Value.X + key.Bounds.Width + 22 > grip.TranslatePoint(default, dialog)!.Value.X)
                throw new Exception("Scrollbar overlaps key badges");
            if (OperatingSystem.IsWindows())
            {
                var point = grip.TranslatePoint(new Point(2, 12), dialog)!.Value;
                var pixel = PixelPoint.FromPoint(point, dialog.RenderScaling);
                SendMessageW(dialog.TryGetPlatformHandle()!.Handle, 0x0200, 0, (pixel.Y << 16) | pixel.X);
                dialog.UpdateLayout();
                Preview("hover");
                if (!bar.IsPointerOver || grip.Bounds.Width != 8)
                    throw new Exception($"Help grip hover: {bar.IsPointerOver}, {grip.Bounds.Width}");
            }
            page.ScrollToEnd();
            await Task.Delay(120);
            if (page.Offset.Y <= 0) throw new Exception("Shortcut list cannot scroll");
            for (int i = 1; i < menu.ItemCount; i++)
            {
                menu.SelectedIndex = i;
                await Task.Delay(80);
                if (page.Offset.Y != 0 || docs.NavigateUri?.Scheme != "https" ||
                    page.GetVisualDescendants().OfType<TextBlock>().Count() < 5)
                    throw new Exception($"Missing summary or link at {i}");
                if (i == 3)
                {
                    if (docs.NavigateUri.AbsolutePath != (english ? "/en/docs/configuration/" : "/docs/configuration/"))
                        throw new Exception("Configuration guide did not follow language");
                    Preview("topic");
                }
            }
            dialog.Width = dialog.MinWidth;
            dialog.Height = dialog.MinHeight;
            menu.SelectedIndex = 0;
            await Task.Delay(200);
            Preview("small");
            if (!page.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text == "Ctrl+Shift+L"))
                throw new Exception("Cannot return to shortcuts");
            dialog.GetVisualDescendants().OfType<Button>().Single(b => b.IsCancel)
                .RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            await Task.Delay(150);
            if (dialog.IsVisible) throw new Exception("Help did not close");
        }
        Console.WriteLine("PASS: localized help, shortcut spacing, scrolling, section navigation and links");
    }

    private static async Task CheckTray(string root)
    {
        var dir = Directory.CreateDirectory(Path.Combine(root, "tray")).FullName;
        using var store = new SecretManager(Path.Combine(dir, "vault.bin"));
        store.Create("disposable test password");
        var pair = await SecretGenerator.Age();
        var key = store.SaveEntry(new ProjectSecret(new SecretTitle(Guid.Empty, "Demo", "Test key", SecretKind.Age),
            pair.Private) { Details = new SecretDetails { PublicKey = pair.Public } }, []);
        var source = await store.ProtectConfiguration(new Configuration("""{"env":"private-demo","group":{"value":"YWRtaW4="}}"""), key.Id, []);
        var window = new StudioWindow(store, dir) { ShowInTaskbar = false, Width = 1400 };
        T Field<T>(string name) where T : Control => window.GetVisualDescendants().OfType<T>()
            .Single(c => Avalonia.Automation.AutomationProperties.GetName(c) == name);
        async Task Click(string name)
        {
            Field<Button>(name).RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            await Task.Delay(250);
        }
        TrayIcon Icon() => (TrayIcon)typeof(StudioWindow).GetField("trayIcon",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(window);
        async Task TrayClick(string text)
        {
            var items = Icon()?.Menu?.Items.OfType<NativeMenuItem>().ToArray();
            if (items == null || !items.Select(i => i.Header).SequenceEqual(["Открыть", "Выйти"]))
                throw new Exception("Unexpected tray menu");
            var item = items.Single(i => i.Header == text);
            typeof(NativeMenuItem).GetInterface("INativeMenuItemExporterEventsImplBridge")!
                .GetMethod("RaiseClicked")!.Invoke(item, null);
            await Task.Delay(180);
        }
        void CloseButton() => SendMessageW(window.TryGetPlatformHandle()!.Handle, 0x0010, 0, 0);
        const string option = "При закрытии сворачивать в системный трей";
        try
        {
            window.Show();
            await Click("Настройки");
            var toggle = Field<ToggleSwitch>(option);
            if (toggle.IsChecked != false || Icon() != null) throw new Exception("Tray must be opt-in");
            toggle.IsChecked = true;
            if (Icon()?.IsVisible != true) throw new Exception("Tray icon missing");
            await Click("Конфигурация");
            var editor = Field<TextBox>("JSON");
            editor.Text = source;
            await Task.Delay(450);
            Field<CheckBox>("Дерево").IsChecked = true;
            var tree = Field<TreeView>("Дерево ключей");
            var preview = Field<CheckBox>("Показать все значения");
            bool Shows(string text) => tree.GetVisualDescendants().OfType<TextBlock>()
                .Any(t => t.Text?.Contains(text, StringComparison.Ordinal) == true);
            async Task Reveal()
            {
                window.Activate();
                for (var i = 0; i < 50 && !window.IsActive; i++) await Task.Delay(40);
                if (!window.IsActive) throw new Exception("Test window did not receive focus");
                preview.IsChecked = true;
                for (var i = 0; i < 200 && !tree.IsEffectivelyEnabled; i++) await Task.Delay(50);
                await Task.Delay(100);
            }
            for (var i = 0; i < 50 && !Shows("••••••••"); i++) await Task.Delay(40);
            if (!Shows("••••••••")) throw new Exception("Masked tree not rendered");
            if (preview.IsChecked == true || Shows("private-demo")) throw new Exception("Unmasked by default");
            var keys = Field<ComboBox>("Ключ age");
            keys.SelectedIndex = -1;
            await Reveal();
            if (preview.IsChecked == true || Shows("private-demo")) throw new Exception("Preview without a key");
            keys.SelectedIndex = 0;
            await Reveal();
            if (!Shows("private-demo")) throw new Exception("Missing secret");
            preview.IsChecked = false;
            if (Shows("private-demo") || !Shows("••••••••")) throw new Exception("Did not mask on toggle");
            preview.IsChecked = true;
            var other = new Window { ShowInTaskbar = false, Width = 100, Height = 100 };
            other.Show();
            other.Activate();
            try
            {
                for (var i = 0; i < 50 && window.IsActive; i++) await Task.Delay(40);
                if (window.IsActive) throw new Exception("Could not test deactivation");
            }
            finally { other.Close(); }
            window.Activate();
            for (var i = 0; i < 200 && !tree.IsEffectivelyEnabled; i++) await Task.Delay(50);
            if (preview.IsChecked == true || Shows("private-demo")) throw new Exception("Preview survived deactivation");
            await Reveal();
            var parent = ((TreeViewItem)tree.Items[0]!).Items.OfType<TreeViewItem>().Single(t => t.Tag is JsonItem { Name: "group" });
            parent.IsExpanded = true;
            await Task.Delay(180);
            if (!Shows("private-demo") || !Shows("YWRtaW4=") || editor.Text != source)
                throw new Exception("Missing preview or changed ciphertext");
            var mode = Field<CheckBox>("Дерево");
            mode.IsChecked = false;
            await Task.Delay(180);
            var presenter = editor.GetVisualDescendants().OfType<SourcePresenter>().Single();
            var previews = presenter.GetValue(SourcePresenter.PreviewsProperty);
            if (!editor.IsReadOnly || editor.Text != source || previews?.Length != 2 || preview.IsChecked != true)
                throw new Exception("Source preview lost or changed ciphertext");
            var token = previews.Single(v => v.Text == "\"private-demo\"");
            var cipher = source[token.Start..token.End].Trim('"');
            if (!cipher.StartsWith("ENC[") || !presenter.TextLayout.TextLines.SelectMany(l => l.TextRuns)
                .Any(r => r.Length == token.End - token.Start && r is Avalonia.Media.TextFormatting.DrawableTextRun))
                throw new Exception("Source preview not rendered");
            async Task<MenuFlyout> ValueMenu(SourcePreview target, double relativeX, bool base64 = false)
            {
                var rect = presenter.TextLayout.HitTestTextPosition(target.Start);
                var p = presenter.TranslatePoint(new Point(rect.Left + rect.Width * relativeX, rect.Center.Y), window)!.Value * window.RenderScaling;
                var coords = (int)p.X | ((int)p.Y << 16);
                var hwnd = window.TryGetPlatformHandle()!.Handle;
                SendMessageW(hwnd, 0x0200, 0, coords);
                SendMessageW(hwnd, 0x0201, 1, coords);
                SendMessageW(hwnd, 0x0202, 0, coords);
                await Task.Delay(150);
                var menu = Avalonia.Controls.Primitives.FlyoutBase.GetAttachedFlyout(editor) as MenuFlyout;
                string[] expected = base64 ? ["Копировать значение", "Копировать декодированный текст", "Редактировать"]
                    : ["Копировать значение", "Редактировать"];
                if (menu?.IsOpen != true || !menu.Items.OfType<MenuItem>().Select(m => m.Header).SequenceEqual(expected))
                {
                    var hit = presenter.TextLayout.HitTestPoint(new Point(rect.Left + rect.Width * relativeX, rect.Center.Y));
                    throw new Exception($"Missing source menu at {rect}, caret {editor.CaretIndex}, token {token.Start}-{token.End}, selected {editor.SelectionStart}-{editor.SelectionEnd}, active {window.IsActive}, open {menu?.IsOpen}, preview {preview.IsChecked}, hit {hit.IsInside} {hit.CharacterHit.FirstCharacterIndex}/{hit.CharacterHit.TrailingLength}");
                }
                return menu;
            }
            var nested = previews.Single(v => v.Text == "\"YWRtaW4=\"");
            (await ValueMenu(nested, .2, true)).Hide();
            await Task.Delay(150);
            var editMenu = await ValueMenu(token, .8);
            editMenu.Items.OfType<MenuItem>().Last().RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(MenuItem.ClickEvent));
            editMenu.Hide();
            await Task.Delay(150);
            if (editor.IsReadOnly || preview.IsChecked != true || editor.SelectedText != cipher ||
                editor.Text != source || presenter.GetValue(SourcePresenter.PreviewsProperty) is not [var visible] || visible != nested)
                throw new Exception("Edit did not select the original encrypted value");
            editor.RaiseEvent(new TextInputEventArgs { RoutedEvent = InputElement.TextInputEvent, Text = "ENC[test]" });
            await Task.Delay(400);
            var delta = "ENC[test]".Length - cipher.Length;
            if (editor.IsReadOnly || preview.IsChecked != true || editor.Text != source.Replace(cipher, "ENC[test]") ||
                presenter.GetValue(SourcePresenter.PreviewsProperty) is not [var shifted] ||
                shifted != (nested with { Start = nested.Start + delta, End = nested.End + delta }))
                throw new Exception("Editing shifted or hid a neighboring preview");
            void DeleteAt(int position, Key key)
            {
                editor.CaretIndex = position;
                editor.ClearSelection();
                editor.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = key });
                if (editor.Text != source.Replace(cipher, "ENC[test]") || preview.IsChecked != true)
                    throw new Exception("Deletion crossed the active scalar boundary");
            }
            DeleteAt(token.Start + 1, Key.Back);
            DeleteAt(token.Start + 1 + "ENC[test]".Length, Key.Delete);
            editor.SelectAll();
            if (!editor.IsReadOnly) throw new Exception("Selection outside the active field remained editable");
            (await ValueMenu(shifted, .8, true)).Hide();
            editor.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Escape });
            await Task.Delay(400);
            if (editor.Text != source || !editor.IsReadOnly || preview.IsChecked != true ||
                presenter.GetValue(SourcePresenter.PreviewsProperty)?.Length != 2)
                throw new Exception("Esc did not restore the source preview");
            mode.IsChecked = true;
            await Task.Delay(120);
            parent = ((TreeViewItem)tree.Items[0]!).Items.OfType<TreeViewItem>().Single(t => t.Tag is JsonItem { Name: "group" });
            parent.IsExpanded = true;
            await Task.Delay(150);
            if (!Shows("private-demo") || !Shows("YWRtaW4=")) throw new Exception("Lost tree previews after editing");
            Console.WriteLine("PASS: inline ciphertext editing, Base64 menu, preview offsets and cancellation");
            CloseButton();
            if (window.IsVisible || preview.IsChecked == true || !store.IsOpen) throw new Exception("Tray close failed");
            await TrayClick("Открыть");
            if (!window.IsVisible || Shows("private-demo") || Shows("YWRtaW4=") || !Shows("••••••••") ||
                editor.Text != source || !parent.IsExpanded) throw new Exception("Tray restore failed");
            CloseButton();
            await TrayClick("Выйти");
            if (Icon() != null || window.IsVisible) throw new Exception("Tray exit failed");
            window = new StudioWindow(new SecretManager(Path.Combine(dir, "second.bin")), dir) { ShowInTaskbar = false };
            window.Show();
            await Click("Настройки");
            toggle = Field<ToggleSwitch>(option);
            if (toggle.IsChecked != true || Icon() == null) throw new Exception("Tray preference not restored");
            toggle.IsChecked = false;
            CloseButton();
            if (window.IsVisible || Icon() != null) throw new Exception("Tray not disabled");
            Console.WriteLine("PASS: SOPS tree, tray close, restore, exit, preference and opt-out");
        }
        finally { if (window.TryGetPlatformHandle() != null) window.Close(); }
    }

    private static async Task CheckUnlockReturn(IClassicDesktopStyleApplicationLifetime desktop, StudioWindow window,
        SecretManager manager, string directory)
    {
        const string master = "disposable return password";
        const string option = "Предлагать разблокировку при возвращении";
        Window Active() => desktop.Windows.Last(w => w.IsVisible);
        void Click(string title) => Active().GetVisualDescendants().OfType<Button>().Single(b =>
            Equals(b.Content, title) || Avalonia.Automation.AutomationProperties.GetName(b) == title)
            .RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        ToggleSwitch Toggle() => window.GetVisualDescendants().OfType<ToggleSwitch>().Single(t =>
            Avalonia.Automation.AutomationProperties.GetName(t) == option);
        void Session(bool locked)
        {
            if (OperatingSystem.IsWindows()) SendMessageW(window.TryGetPlatformHandle()!.Handle, 0x02B1, locked ? 7 : 8, 0);
            else if (locked) window.OnComputerLocked();
            else window.OnComputerUnlocked();
        }
        async Task<TextBox> Prompt(string name)
        {
            for (var i = 0; i < 80 && Active() == window; i++) await Task.Delay(25);
            await Task.Delay(150);
            if (Active() == window || manager.IsOpen)
            {
                var state = new[] { "promptOnReturn", "sessionAway", "unlockRequested", "promptingOnReturn", "busy", "pendingSystemLock" }
                    .Select(k => k + "=" + typeof(StudioWindow).GetField(k, System.Reflection.BindingFlags.Instance |
                        System.Reflection.BindingFlags.NonPublic)?.GetValue(window));
                throw new Exception($"Missing {name} prompt. Active={window.IsActive}, {window.WindowState}, {string.Join(", ", state)}");
            }
            var box = Active().GetVisualDescendants().OfType<TextBox>().Single();
            if (Avalonia.Automation.AutomationProperties.GetName(box) != name || !box.IsFocused)
                throw new Exception($"Missing {name} focus");
            return box;
        }
        void Preview(string file)
        {
            if (Environment.GetEnvironmentVariable("STUDIO_TEST_PREVIEW") != "1") return;
            var content = Active();
            using var image = new Avalonia.Media.Imaging.RenderTargetBitmap(PixelSize.FromSize(content.Bounds.Size, 1));
            image.Render(content);
            image.Save(Path.Combine(AppContext.BaseDirectory, file + ".png"));
        }
        window.RequestedThemeVariant = ThemeVariant.Dark;
        window.Activate();
        manager.Create(master);
        Click("Настройки");
        await Task.Delay(150);
        if (Toggle().IsChecked != false) throw new Exception("Opt-in required");
        Session(true); Session(false); await Task.Delay(150);
        if (Active() != window || manager.IsOpen) throw new Exception("Unexpected prompt when disabled");
        Toggle().IsChecked = true;
        if (File.ReadAllText(Path.Combine(directory, "prompt-on-return.txt")) != "1") throw new Exception("Missing preference");
        Session(true); Session(false); await Task.Delay(150);
        if (Active() != window) throw new Exception("Prompt for a previously closed vault");
        Console.WriteLine("PASS: unlock prompt opt-in and previously locked vault");
        manager.Unlock(master);
        Session(true);
        await Task.Delay(100);
        if (Active() != window || manager.IsOpen) throw new Exception("Prompt before return");
        Session(false); Session(false);
        var password = await Prompt("Мастер-пароль контейнера");
        Preview("return-master");
        Click("Показать");
        if (!password.RevealPassword) throw new Exception("Missing password reveal");
        password.Text = "wrong";
        Click("Открыть"); await Task.Delay(150);
        if (manager.IsOpen || password.RevealPassword || !string.IsNullOrEmpty(password.Text)) throw new Exception("Master password retry");
        password.Text = master; Click("Открыть"); await Task.Delay(180);
        if (!manager.IsOpen || Active() != window) throw new Exception("Master unlock failed");
        manager.SetUsePinForSecrets(true);
        Console.WriteLine("PASS: one return dialog, master password retry and successful authentication");
        const string pinLabel = "Введите PIN для разблокировки";
        Session(true); Session(false);
        var pin = await Prompt(pinLabel);
        Preview("return-pin");
        var methods = Active().GetVisualDescendants().OfType<Button>().Single(b => Equals(b.Content, "Ввести мастер-пароль"));
        if (methods.Flyout != null) throw new Exception("Unexpected biometrics");
        int selected = 0;
        StudioWindow.AddUnlockMenu(methods, () => selected = 1, () => selected = 2);
        await Task.Delay(150);
        Preview("return-pin-options");
        var choices = ((MenuFlyout)methods.Flyout!).Items.Cast<MenuItem>().ToArray();
        if (choices.Length != 2 || !Equals(choices[0].Header, WindowsHello.Name) || !Equals(choices[1].Header, "Ввести мастер-пароль"))
            throw new Exception("Unlock alternatives");
        choices[0].RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(MenuItem.ClickEvent));
        if (selected != 2) throw new Exception("Hello handler");
        choices[1].RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(MenuItem.ClickEvent));
        if (selected != 1) throw new Exception("Master handler");
        pin.Text = "012"; await Task.Delay(100);
        Session(true); Session(false);
        var retry = await Prompt(pinLabel);
        if (retry == pin || !string.IsNullOrEmpty(retry.Text)) throw new Exception("PIN not reset on relock");
        Click("Отмена"); await Task.Delay(150);
        Session(false); await Task.Delay(150);
        if (Active() != window || !manager.CanResumeVault) throw new Exception("Cancel reopened or unlocked");
        Console.WriteLine("PASS: direct master action, two-method menu, repeated lock, cancel and duplicate notification");
        if (!manager.Resume("012345")) throw new Exception("Test PIN");
        if (OperatingSystem.IsWindows())
        {
            window.WindowState = WindowState.Minimized;
            await Task.Delay(250);
            Session(true); Session(false); await Task.Delay(200);
            if (Active() != window || window.WindowState != WindowState.Minimized) throw new Exception("Stole focus");
            window.WindowState = WindowState.Normal;
            window.Activate();
        }
        else { Session(true); Session(false); }
        var unlockPin = await Prompt(pinLabel);
        unlockPin.Text = "01234567"; await Task.Delay(150);
        if (manager.AttemptsLeft != 5 || unlockPin.Text != "01234567") throw new Exception("Automatic PIN check");
        unlockPin.Text = "0123"; await Task.Delay(100);
        Click("Разблокировать"); await Task.Delay(150);
        if (manager.AttemptsLeft != 4 || !string.IsNullOrEmpty(unlockPin.Text) || !unlockPin.IsFocused)
            throw new Exception("Shorter PIN submission did not count exactly once");
        unlockPin.Text = "012345"; await Task.Delay(150);
        if (manager.IsOpen || manager.AttemptsLeft != 4) throw new Exception("PIN verified on input");
        unlockPin.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Enter });
        await Task.Delay(200);
        if (!manager.IsOpen || Active() != window) throw new Exception("PIN unlock failed");
        Toggle().IsChecked = false;
        Session(true); Session(false); await Task.Delay(150);
        if (Active() != window || manager.IsOpen || File.ReadAllText(Path.Combine(directory, "prompt-on-return.txt")) != "0")
            throw new Exception("Cannot disable prompt");
        Console.WriteLine("PASS: return, PIN authentication and opt-out");

        const string startup = "Предлагать разблокировать хранилище при запуске";
        var profile = Path.Combine(directory, "startup");
        var vault = Path.Combine(profile, "vault.bin");
        Directory.CreateDirectory(profile);
        using (var seed = new SecretManager(vault)) seed.Create(master);
        void Launch()
        {
            manager = new SecretManager(vault);
            window = new StudioWindow(manager, profile) { ShowInTaskbar = false };
            window.Show();
            window.Activate();
        }
        ToggleSwitch StartupToggle() => window.GetVisualDescendants().OfType<ToggleSwitch>().Single(t =>
            Avalonia.Automation.AutomationProperties.GetName(t) == startup);
        Launch();
        await Prompt("Мастер-пароль контейнера");
        Click("Отмена"); await Task.Delay(150);
        window.Hide(); window.Show(); window.Activate(); await Task.Delay(250);
        if (Active() != window || manager.IsOpen) throw new Exception("Startup prompt repeated after cancel");
        Click("Настройки"); await Task.Delay(150);
        if (StartupToggle().IsChecked != true || Toggle().IsChecked != false) throw new Exception("Prompt defaults");
        StartupToggle().IsChecked = false;
        window.Close();
        Launch(); await Task.Delay(300);
        if (Active() != window || manager.IsOpen) throw new Exception("Startup prompt despite opt-out");
        Click("Настройки"); await Task.Delay(150);
        if (StartupToggle().IsChecked != false) throw new Exception("Startup preference lost");
        StartupToggle().IsChecked = true;
        window.Close();
        Launch();
        (await Prompt("Мастер-пароль контейнера")).Text = master;
        Click("Открыть"); await Task.Delay(200);
        if (!manager.IsOpen || Active() != window) throw new Exception("Startup unlock failed");
        window.Close();
        Console.WriteLine("PASS: startup unlock default, cancel, tray restore, opt-out and re-enable");
    }

    [DllImport("user32.dll")]
    private static extern nint SendMessageW(nint window, uint message, nint reason, nint data);
}

internal sealed class TestAgent : IStudioAgent
{
    internal bool Online;
    internal int Count;
    private AgentIdentity[] keys = [];
    public Task<AgentSnapshot> List(AgentSelection selection)
    {
        if (!Online) throw new InvalidOperationException("ssh-agent offline");
        var mode = selection.Mode == AgentMode.Auto ? AgentMode.OpenSsh : selection.Mode;
        return Task.FromResult(new AgentSnapshot(mode, LocalAgent.WindowsPipe, mode == AgentMode.OpenSsh, keys));
    }
    public async Task Add(AgentSnapshot target, string privateKey)
    {
        var key = await SecretGenerator.Import(System.Text.Encoding.UTF8.GetBytes(privateKey), SecretKind.Ssh);
        keys = [AgentIdentity.Parse(key.Pair.Public + " external-comment")];
        Count++;
    }
}
