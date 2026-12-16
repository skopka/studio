using System.Runtime.InteropServices;
using Avalonia.Controls;
using Avalonia.Layout;

namespace Skopka.Studio;

internal sealed partial class StudioWindow
{
    private readonly Button screenLock = new(), fullLock = new();
    private bool pendingSystemLock;
    private nint notificationWindow;

    private int idleMinutes = 15;
    private long lastActivity;
    private static readonly int[] IdleChoices = [0, 5, 15, 30, 60, 240];

    internal static string IdleLabel(int minutes) => minutes switch
    {
        0 => Ui.Text("Выкл."),
        60 => Ui.Text("1 час"),
        240 => Ui.Text("4 часа"),
        _ => string.Format(Ui.Text("{0} мин"), minutes)
    };

    private void WatchIdleTime()
    {
        var path = Path.Combine(preferences, "idle-minutes.txt");
        try
        {
            if (int.TryParse(File.ReadAllText(path), out int saved) && IdleChoices.Contains(saved)) idleMinutes = saved;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        lastActivity = Environment.TickCount64;
        AddHandler(PointerMovedEvent, (_, _) => lastActivity = Environment.TickCount64, Avalonia.Interactivity.RoutingStrategies.Tunnel, true);
        AddHandler(PointerPressedEvent, (_, _) => lastActivity = Environment.TickCount64, Avalonia.Interactivity.RoutingStrategies.Tunnel, true);
        AddHandler(KeyDownEvent, (_, _) => lastActivity = Environment.TickCount64, Avalonia.Interactivity.RoutingStrategies.Tunnel, true);
        var timer = new Avalonia.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
        timer.Tick += (_, _) =>
        {
            if (!manager.IsOpen) { lastActivity = Environment.TickCount64; return; }
            if (idleMinutes > 0 && Environment.TickCount64 - lastActivity >= idleMinutes * 60_000L)
                OnComputerLocked();
        };
        Opened += (_, _) => timer.Start();
        Closed += (_, _) => timer.Stop();
    }

    private Control IdleSetting()
    {
        var button = new Button { Content = IdleLabel(idleMinutes) };
        var menu = new MenuFlyout();
        foreach (var minutes in IdleChoices)
        {
            var option = new MenuItem { Header = IdleLabel(minutes) };
            option.Click += (_, _) =>
            {
                idleMinutes = minutes;
                lastActivity = Environment.TickCount64;
                button.Content = option.Header;
                try { Directory.CreateDirectory(preferences); AtomicFile.WriteText(Path.Combine(preferences, "idle-minutes.txt"), minutes.ToString()); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                { SetStatus(Ui.Text("Не удалось сохранить таймер блокировки."), error: true); }
            };
            menu.Items.Add(option);
        }
        button.Flyout = menu;
        return SettingRow(Ui.Text("Блокировка при бездействии"), button);
    }

    private void RefreshSessionActions()
    {
        screenLock.IsEnabled = manager.IsOpen;
        fullLock.IsEnabled = manager.IsOpen || (manager.ScreenLocked && manager.Exists);
    }

    private void LockStudio(bool full)
    {
        secureClipboard.Clear();
        if (Content is Control surface) surface.IsVisible = false;
        ResetNavigation();
        string? warning = null;
        try
        {
            if (manager.IsOpen)
            {
                try { SaveDrafts(true); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.Cryptography.CryptographicException or System.Text.Json.JsonException)
                { warning = Ui.Text("Не удалось сохранить черновики. Сохраните изменения в файл."); }
            }
            if (full) manager.Lock();
            else if (manager.IsOpen)
            {
                if (manager.UsePinForSecrets) manager.LockScreen();
                else manager.Lock();
            }
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or System.Security.Cryptography.CryptographicException or DllNotFoundException or EntryPointNotFoundException)
        {
            manager.Lock();
            warning = Ui.Text("Настройки PIN недоступны. Контейнер закрыт.");
        }
        ClearDocument();
        AfterAuthentication();
        if (Content is Control shell) shell.IsVisible = true;
        if (warning != null) SetStatus(warning, error: true);
    }

    private void AfterAuthentication()
    {
        if (section == settingsNav) Settings();
        else if (section == homeNav) Home();
        else if (section == agentNav) ShowAgent();
        else if (section == sopsNav && refreshConfiguration != null)
        {
            RefreshSessionActions();
            RefreshProjects();
            refreshConfiguration(Guid.Empty);
            SetStatus("");
        }
        else Container();
    }

    private async Task DisablePin()
    {
        var input = PinInput();
        var saved = await ConfirmCredential(Ui.Text("Отключить PIN"), Ui.Text("Текущий PIN"), Ui.Text("Отключить PIN"), input,
            pin => manager.UpdatePin(pin, null), Ui.Text("Быстрая разблокировка Studio и секретов по PIN будет отключена."), true);
        if (pendingSystemLock) return;
        Settings();
        if (saved) SetStatus(Ui.Text("PIN отключён."));
    }

    private Button CancelSettings() => Action(Ui.Text("Отмена"), () => { Settings(); return Task.CompletedTask; });
    private static TextBox PinInput() => new() { PasswordChar = '●', MaxLength = StudioPin.MaxLength, IsUndoEnabled = false };

    private Task UnlockWithPin() => UnlockWithPin(null);

    private async Task UnlockWithPin(string? dialogTitle)
    {
        var pin = PinInput();
        var dialog = PinWindow(dialogTitle ?? (section == settingsNav ? Ui.Text("Перенос хранилища") : SectionTitle()));
        var prompt = Ui.Text("Введите PIN для разблокировки");
        Avalonia.Automation.AutomationProperties.SetName(pin, prompt);
        var heading = Label(prompt, 18);
        heading.TextAlignment = Avalonia.Media.TextAlignment.Center;
        var dots = Label("_", 24);
        dots.HorizontalAlignment = HorizontalAlignment.Center;
        dots.VerticalAlignment = VerticalAlignment.Center;
        dots.IsHitTestVisible = false;
        pin.Opacity = 0;
        var entry = new Grid { Height = 48, Children = { pin, dots } };
        var error = ErrorLabel("");
        error.TextAlignment = Avalonia.Media.TextAlignment.Center;
        error.IsVisible = false;
        var master = new Button { Content = Ui.Text("Ввести мастер-пароль") };
        var hello = new Button { Content = WindowsHello.Name, IsEnabled = false };
        Button? alternative = null;
        string? recoveryFailure = null;
        void Choose(Button button)
        {
            alternative = button;
            pinDialog?.Close(false);
        }
        master.Click += (_, _) => Choose(master);
        hello.Click += (_, _) => Choose(hello);
        if (WindowsHello.Supported && manager.HelloEnabled) _ = CheckHelloAvailability(hello);
        var cancel = new Button { Content = Ui.Text("Отмена"), IsCancel = true };
        cancel.Click += (_, _) => dialog.Close(false);
        var actions = WindowsHello.Supported ? Row(hello, master, cancel) : Row(master, cancel);
        actions.HorizontalAlignment = HorizontalAlignment.Center;
        dialog.Content = new StackPanel { Margin = new Avalonia.Thickness(22), Spacing = 12,
            Children = { heading, entry, actions, error } };
        int? expectedLength = manager.PinDigits is >= StudioPin.MinLength and <= StudioPin.MaxLength
            ? manager.PinDigits : null;
        if (expectedLength == null) heading.Text = Ui.Text("Введите PIN и нажмите Enter");
        pin.TextChanged += (_, _) => CheckPin(false);
        pin.KeyDown += (_, e) =>
        {
            if (e.Key == Avalonia.Input.Key.Enter && expectedLength == null) { e.Handled = true; CheckPin(true); }
        };
        void CheckPin(bool confirm)
        {
            if (pendingSystemLock || !dialog.IsVisible) return;
            var value = pin.Text ?? "";
            dots.Text = value.Length == 0 ? "_" : new string('●', value.Length);
            if (value.Length == 0) return;
            error.IsVisible = false;
            if (!value.All(char.IsAsciiDigit)) { pin.Text = ""; return; }
            // Without a length hint, only verify a complete submission, never each prefix.
            if (value.Length < StudioPin.MinLength || (!confirm && value.Length < (expectedLength ?? StudioPin.MaxLength))) return;
            try
            {
                if (manager.Resume(value)) { dialog.Close(true); return; }
                if (!manager.ScreenLocked) { dialog.Close(false); return; }
                error.Text = string.Format(Ui.Text("Неверный PIN. Осталось попыток: {0}."), manager.AttemptsLeft);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or System.Security.Cryptography.CryptographicException)
            {
                if (!manager.ScreenLocked)
                {
                    recoveryFailure = Ui.Text("Не удалось восстановить сеанс. Введите мастер-пароль.");
                    dialog.Close(false);
                    return;
                }
                error.Text = ex.Message;
            }
            error.IsVisible = true;
            pin.Text = "";
            pin.Focus();
        }
        dialog.Opened += (_, _) => Avalonia.Threading.Dispatcher.UIThread.Post(() => pin.Focus(), Avalonia.Threading.DispatcherPriority.Input);
        pinDialog = dialog;
        try { await dialog.ShowDialog<bool>(this); }
        finally { pin.Text = ""; pinDialog = null; }
        if (pendingSystemLock) return;
        if (alternative == master) { await OpenContainer(dialogTitle); return; }
        if (alternative == hello)
        {
            var verified = await manager.ResumeWithHello(TryGetPlatformHandle()?.Handle ?? 0);
            if (pendingSystemLock) return;
            if (!verified) { SetStatus(Ui.Text("Введите PIN Studio.")); return; }
        }
        if (manager.IsOpen) AfterAuthentication();
        else if (!manager.ScreenLocked)
        {
            AfterAuthentication();
            SetStatus(recoveryFailure ?? Ui.Text("Пять неверных попыток. Введите мастер-пароль."), error: true);
        }
        else SetStatus("");
    }

    private void WatchSystemSession()
    {
        if (OperatingSystem.IsMacOS())
        {
            MacSecurity.Locked callback = () => Avalonia.Threading.Dispatcher.UIThread.Post(OnComputerLocked);
            Opened += (_, _) => MacSecurity.studio_watch(callback);
            Closed += (_, _) => { MacSecurity.studio_watch(null); GC.KeepAlive(callback); };
            return;
        }
        if (OperatingSystem.IsLinux())
        {
            var stop = new CancellationTokenSource();
            Opened += async (_, _) =>
            {
                if (!LinuxSession.DisableDumps()) SetStatus(Ui.Text("Не удалось отключить дампы памяти."), error: true);
                await LinuxSession.Watch(OnComputerLocked,
                    () => SetStatus(Ui.Text("Автоблокировка Linux недоступна. Блокируйте секреты вручную."), error: true), stop.Token);
            };
            Closed += (_, _) => stop.Cancel();
            return;
        }
        if (!OperatingSystem.IsWindows()) return;
        Opened += (_, _) =>
        {
            var handle = TryGetPlatformHandle()?.Handle ?? 0;
            if (handle == 0 || !WTSRegisterSessionNotification(handle, 0))
            {
                SetStatus(Ui.Text("Уведомления Windows недоступны. Блокируйте Studio вручную."), error: true);
                return;
            }
            notificationWindow = handle;
            Win32Properties.AddWndProcHookCallback(this, OnSessionMessage);
        };
        Closed += (_, _) =>
        {
            if (notificationWindow == 0) return;
            Win32Properties.RemoveWndProcHookCallback(this, OnSessionMessage);
            WTSUnRegisterSessionNotification(notificationWindow);
        };
    }

    private nint OnSessionMessage(nint hwnd, uint message, nint reason, nint data, ref bool handled)
    {
        const uint sessionChange = 0x02B1;
        const int sessionLock = 7;
        if (message == sessionChange && reason == sessionLock) OnComputerLocked();
        return 0;
    }

    internal void OnComputerLocked()
    {
        secureClipboard.Clear();
        if (busy)
        {
            projectPicker.Flyout?.Hide();
            pendingSystemLock = true;
            if (Content is Control shell) shell.IsVisible = false;
            pinDialog?.Close(false);
        }
        else LockStudio(false);
    }

    [DllImport("wtsapi32.dll")]
    private static extern bool WTSRegisterSessionNotification(nint window, uint flags);
    [DllImport("wtsapi32.dll")]
    private static extern bool WTSUnRegisterSessionNotification(nint window);
}
