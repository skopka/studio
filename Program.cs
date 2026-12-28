using Avalonia;
using Avalonia.Controls;
using Avalonia.Automation;
using Avalonia.Controls.Templates;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Platform;
using Avalonia.Markup.Xaml.Styling;
using Avalonia.Styling;
using Avalonia.Themes.Fluent;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Skopka.Studio;

internal static class Program
{
    [STAThread]
    public static void Main(string[] args)
    {
        if (args is ["--kdbx-reader"]) { Environment.ExitCode = ImportSafety.Worker(); return; }
#if WINDOWS
        if (args.Length != 0 && args[0].StartsWith("chrome-extension://", StringComparison.Ordinal))
        {
            Environment.ExitCode = BrowserHost.Run(args);
            return;
        }
#endif
        AppBuilder.Configure<App>().UsePlatformDetect().StartWithClassicDesktopLifetime(args);
    }
}

public sealed class App : Application
{
    public override void Initialize()
    {
        var fluent = new FluentTheme();
        fluent.Palettes[ThemeVariant.Dark] = new ColorPaletteResources { Accent = Color.Parse("#80DFBF") };
        fluent.Palettes[ThemeVariant.Light] = new ColorPaletteResources { Accent = Color.Parse("#11654E") };
        Styles.Add(fluent);
        RequestedThemeVariant = ThemeVariant.Dark;
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            Ui.LoadLanguage(StudioWindow.SettingsDirectory);
            FileStream? instance = null;
            try { instance = StudioLock.Start(StudioWindow.SettingsDirectory); }
            catch (StudioInUseException ex) { desktop.MainWindow = StartupMessage(ex.Message); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                desktop.MainWindow = StartupMessage(Ui.Text("Не удалось открыть папку настроек или файл блокировки. Проверьте права доступа и свободное место на диске."));
            }
            if (instance != null)
            {
                desktop.Exit += (_, _) => instance.Dispose();
                try { desktop.MainWindow = new StudioWindow(); }
                catch (InvalidDataException ex) { desktop.MainWindow = StartupMessage(ex.Message); }
            }
        }
        base.OnFrameworkInitializationCompleted();
    }

    private static Window StartupMessage(string message)
    {
        var close = new Button { Content = Ui.Text("Закрыть"), IsDefault = true, IsCancel = true,
            HorizontalAlignment = HorizontalAlignment.Right };
        var window = new Window
        {
            Title = "Skopka Studio", Width = 420, SizeToContent = SizeToContent.Height,
            CanResize = false, WindowStartupLocation = WindowStartupLocation.CenterScreen,
            Content = new StackPanel
            {
                Margin = new Thickness(24), Spacing = 20,
                Children = { new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap, FontSize = 16 }, close }
            }
        };
        close.Click += (_, _) => window.Close();
        return window;
    }
}

internal sealed partial class StudioWindow : Window
{
    internal static readonly string SettingsDirectory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Skopka", "Studio");
    private readonly SecretManager manager;
    private readonly TextBlock status = new() { TextWrapping = TextWrapping.Wrap, MinHeight = 24 };
    private StackPanel body = new();
    private bool busy;

    public StudioWindow() : this(new SecretManager(Path.Combine(SettingsDirectory, "vault.bin")))
    {
        EnableStartupUpdateCheck();
    }

    private readonly string preferences;

    private readonly Func<Task<bool>> hardwareAvailable;

    internal StudioWindow(SecretManager manager, string? preferencesDirectory = null, Func<Task<bool>>? hardwareAvailable = null)
    {
        this.manager = manager;
        this.hardwareAvailable = hardwareAvailable ?? (() => Task.Run(SessionKey.HardwareAvailable));
        preferences = preferencesDirectory ?? SettingsDirectory;
        workspaceTabs = allTabs;
        if (preferencesDirectory != null) Ui.LoadLanguage(preferences);
        Title = "Skopka Studio";
        var assets = new Uri("avares://Skopka.Studio/Assets/");
        Styles.Add(new StyleInclude(assets) { Source = new Uri(assets, "Brand.axaml") });
        using var icon = AssetLoader.Open(new Uri(assets, "studio.png"));
        Icon = new WindowIcon(icon);
        status.Classes.Add("secondary");
        Width = 1100; Height = 740; MinWidth = 870; MinHeight = 540;
        RememberWindowSize();
        OnFirstOpen((_, _) => RestoreLocalApi());
        Closed += (_, _) => StopLocalApi();
        Closed += (_, _) => manager.Dispose();
        WatchConfigurationTabs();
        Closed += (_, _) => secureClipboard.Clear();
        Closing += async (_, e) =>
        {
            if (busy) { e.Cancel = true; return; }
            if (approvedClose) return;
            if (trayIcon != null && e.CloseReason == WindowCloseReason.WindowClosing && !e.IsProgrammatic)
            {
                e.Cancel = true;
                maskConfigurationValues?.Invoke();
                hiddenInTray = true;
                Hide();
                return;
            }
            var (form, drafts) = PendingEdits();
            if (!form && !drafts) return;
            if (drafts && manager.IsOpen)
            {
                if (!TrySaveDrafts()) { e.Cancel = true; return; }
                if (!form) return;
            }
            e.Cancel = true;
            bool exit = false;
            await RunAction(async () =>
            {
                if (form && !await ConfirmDiscard()) return;
                if (drafts && !manager.IsOpen)
                {
                    if (!manager.Exists) exit = await ConfirmDiscard(message: Ui.Text("Без контейнера черновики не сохранятся. Выйти и потерять правки?"));
                    else exit = await ConfirmLockedDrafts();
                }
                else exit = true;
            });
            if (!exit || pendingSystemLock) return;
            approvedClose = true;
            hasChanges = null;
            Close();
        };
        BuildShell();
        InitializeTray();
        WatchSystemSession();
        WatchIdleTime();
        WatchMouseNavigation();
        Home();
    }

    // Show() after a trip to the tray raises Opened again.
    private void OnFirstOpen(EventHandler handler)
    {
        Opened += Start;
        void Start(object? sender, EventArgs args)
        {
            Opened -= Start;
            handler(sender, args);
        }
    }

    private sealed record WindowSize(double Width, double Height, bool Maximized);

    private void RememberWindowSize()
    {
        var path = Path.Combine(preferences, "window-size.json");
        var normal = new WindowSize(Width, Height, false);
        try
        {
            if (File.Exists(path) && JsonSerializer.Deserialize<WindowSize>(File.ReadAllText(path)) is { } saved &&
                double.IsFinite(saved.Width) && double.IsFinite(saved.Height) && saved.Width > 0 && saved.Height > 0)
            {
                var screen = Screens.Primary;
                var maxWidth = screen == null ? 16384 : screen.WorkingArea.Width / screen.Scaling - 16;
                var maxHeight = screen == null ? 16384 : screen.WorkingArea.Height / screen.Scaling - 48;
                Width = Math.Clamp(saved.Width, MinWidth, Math.Max(MinWidth, maxWidth));
                Height = Math.Clamp(saved.Height, MinHeight, Math.Max(MinHeight, maxHeight));
                normal = new WindowSize(Width, Height, saved.Maximized);
                if (saved.Maximized) WindowState = WindowState.Maximized;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { }

        SizeChanged += (_, e) =>
        {
            if (WindowState == WindowState.Normal && e.NewSize.Width >= MinWidth && e.NewSize.Height >= MinHeight)
                normal = new WindowSize(e.NewSize.Width, e.NewSize.Height, false);
        };
        PropertyChanged += (_, e) =>
        {
            if (e.Property == WindowStateProperty && WindowState is WindowState.Normal or WindowState.Maximized)
                normal = normal with { Maximized = WindowState == WindowState.Maximized };
        };
        Closed += (_, _) =>
        {
            try
            {
                Directory.CreateDirectory(preferences);
                AtomicFile.WriteText(path, JsonSerializer.Serialize(normal));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        };
    }

    private static TextBlock Label(string text, int size = 15) =>
        new() { Text = text, FontSize = size, TextWrapping = TextWrapping.Wrap };

    private static TextBlock ErrorLabel(string text, int size = 15)
    {
        var label = Label(text, size);
        label.Classes.Add("error");
        return label;
    }

    private static void SetMessage(TextBlock target, string text, bool error = false)
    {
        target.Classes.Set("error", error);
        target.Text = text;
    }

    private void SetStatus(string text, bool error = false)
    {
        copyDecoded.IsVisible = false;
        SetMessage(status, text, error);
    }

    private Button Action(string title, Func<Task> run, string? role = null)
    {
        var button = new Button { Content = title, MinHeight = 38, VerticalContentAlignment = VerticalAlignment.Center, HorizontalContentAlignment = HorizontalAlignment.Center };
        if (role != null) button.Classes.Add(role);
        button.Click += async (_, _) => await RunAction(run);
        return button;
    }

    private bool approvedClose;
    private Func<bool>? hasChanges;

    // Configuration edits can be restored. Other forms must never be silently discarded.
    private (bool Form, bool Drafts) PendingEdits()
    {
        bool changed = hasChanges?.Invoke() == true;
        bool field = changed && section == sopsNav && returnToCard == null;
        bool drafts = recovery.Count != 0 || field || AllTabSets.Any(set =>
            set.Open.Any(t => !t.Protected && (t.Dirty || t.Edit != null || t.Persisted)));
        return (changed && !field, drafts);
    }

    private Task<bool> ConfirmDiscard(Window? owner = null, string? message = null, string? title = null,
        string discard = "Да", string keep = "Нет") =>
        ConfirmAction(title ?? Ui.Text("Несохранённые изменения"),
            Label(message ?? Ui.Text("Есть несохранённые изменения. Если продолжить, они будут потеряны. Продолжить без сохранения?")),
            discard, keep, owner);

    private async Task<bool> ConfirmAction(string title, Control content, string discard, string keep, Window? owner = null)
    {
        if (pendingSystemLock) return false;
        var dialog = PinWindow(title);
        var yes = new Button { Content = Ui.Text(discard), MinWidth = 80, HorizontalContentAlignment = HorizontalAlignment.Center };
        yes.Classes.Add("danger");
        var no = new Button { Content = Ui.Text(keep), IsCancel = true, IsDefault = true,
            MinWidth = 80, HorizontalContentAlignment = HorizontalAlignment.Center };
        yes.Click += (_, _) => dialog.Close(true);
        no.Click += (_, _) => dialog.Close(false);
        dialog.Content = new StackPanel { Margin = new Thickness(24), Spacing = 18, Children = {
            content, Row(yes, no) } };
        dialog.Opened += (_, _) => Avalonia.Threading.Dispatcher.UIThread.Post(() => no.Focus(), Avalonia.Threading.DispatcherPriority.Input);
        var previous = pinDialog;
        pinDialog = dialog;
        try { return await dialog.ShowDialog<bool>(owner ?? this) && !pendingSystemLock; }
        finally { pinDialog = previous; SetStatus(""); }
    }

    private Task RunNavigation(Func<Task> navigate) => RunAction(async () =>
    {
        if (finishConfigurationEdit != null && returnToCard == null)
        {
            if (!await finishConfigurationEdit()) return;
        }
        else if (hasChanges?.Invoke() == true && !await ConfirmDiscard()) return;
        if (!pendingSystemLock) await navigate();
    });

    private async Task RunAction(Func<Task> run)
    {
        if (busy) return;
        busy = true;
        body.IsEnabled = false;
        editorCommands.IsEnabled = false;
        SetStatus(Ui.Text("Выполняется…"));
        try { await run(); }
        catch (ProjectSelectionException ex)
        {
            SetStatus(ex.Message, error: true);
            if (pendingSystemLock) return;
            var dialog = PinWindow(Ui.Text("Переключение проекта"));
            var close = new Button { Content = Ui.Text("Закрыть"), IsDefault = true, IsCancel = true };
            close.Click += (_, _) => dialog.Close();
            dialog.Content = new StackPanel { Margin = new Thickness(24), Spacing = 16,
                Children = { ErrorLabel(ex.Message), close } };
            var previous = pinDialog;
            pinDialog = dialog;
            try { await dialog.ShowDialog(previous ?? this); }
            finally { pinDialog = previous; }
        }
        catch (CryptographicException) { SetStatus(Ui.Text("Неверный пароль или повреждённое хранилище."), error: true); }
        catch (JsonException) { SetStatus(Ui.Text("Проверьте синтаксис JSON. Строки вводятся в двойных кавычках."), error: true); }
        catch (YamlDotNet.Core.YamlException) { SetStatus(Ui.Text("Не удалось прочитать структуру YAML."), error: true); }
        catch (OperationCanceledException) { SetStatus(Ui.Text("Время ожидания истекло."), error: true); }
        catch (Exception ex) { SetStatus(ex is IOException or InvalidOperationException or InvalidDataException ? ex.Message : Ui.Text("Операция завершилась ошибкой."), error: true); }
        finally
        {
            busy = false;
            if (pendingSystemLock)
            {
                pendingSystemLock = false;
                LockStudio(false);
                if (Content is Control shell) shell.IsVisible = true;
                QueueUnlockPrompt();
            }
            body.IsEnabled = true;
            editorCommands.IsEnabled = section != sopsNav || returnToCard == null;
        }
    }

    private void Page(string heading, Guid? entry = null)
    {
        displayEntry = null;
        returnToCard = null;
        if (section != sopsNav) RememberPage(entry);
        hasChanges = null;
        RefreshSessionActions();
        RefreshProjects();
        work.Offset = default;
        body = new StackPanel { Spacing = 16, Margin = new Thickness(36, 34) };
        body.Children.Add(new TextBlock { Text = heading, FontSize = 32, FontWeight = FontWeight.SemiBold });
        work.Content = body;
        SetStatus("");
    }

    private static StackPanel Row(params Control[] controls)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        foreach (var control in controls) row.Children.Add(control);
        return row;
    }

    private readonly Dictionary<Guid, string> lastSopsFolders = new();

    private async Task<string?> Pick(string title, string[] patterns, bool rememberFolder = true)
    {
        var project = manager.CurrentProject?.Id;
        var folder = rememberFolder && project.HasValue ? lastSopsFolders.GetValueOrDefault(project.Value) : null;
        var start = Path.IsPathFullyQualified(folder ?? "") && Directory.Exists(folder)
            ? await StorageProvider.TryGetFolderFromPathAsync(folder) : null;
        var selection = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions {
            SuggestedStartLocation = start,
            Title = title, FileTypeFilter = [new FilePickerFileType(title) { Patterns = patterns }]
        });
        var path = selection.FirstOrDefault()?.TryGetLocalPath();
        if (project.HasValue && rememberFolder && Path.GetDirectoryName(path) is string directory)
            lastSopsFolders[project.Value] = directory;
        return path;
    }

}
