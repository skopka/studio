using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;

namespace Skopka.Studio;

internal sealed partial class StudioWindow
{
    private Window? pinDialog;

    private Window PinWindow(string title)
    {
        var dialog = new Window
        {
            Title = title,
            Width = 410, SizeToContent = SizeToContent.Height, CanResize = false,
            ShowInTaskbar = false, WindowStartupLocation = WindowStartupLocation.CenterOwner,
            RequestedThemeVariant = ActualThemeVariant, Icon = Icon
        };
        dialog.Styles.Add(new Avalonia.Markup.Xaml.Styling.StyleInclude(new Uri("avares://Skopka.Studio/"))
            { Source = new Uri("avares://Skopka.Studio/Assets/Brand.axaml") });
        return dialog;
    }

    private Task<bool> ConfirmCredential(string title, string prompt, string confirm,
        TextBox password, Action<string> authenticate, string? description = null, bool destructive = false,
        IReadOnlyList<Control>? fields = null, CheckBox? confirmation = null, Window? owner = null) =>
        ConfirmCredentialAsync(title, prompt, confirm, password, value =>
        {
            authenticate(value);
            return Task.CompletedTask;
        }, description, destructive, fields, confirmation, owner);

    private async Task<bool> ConfirmCredentialAsync(string title, string prompt, string confirm,
        TextBox password, Func<string, Task> authenticate, string? description = null, bool destructive = false,
        IReadOnlyList<Control>? fields = null, CheckBox? confirmation = null, Window? owner = null)
    {
        var dialog = PinWindow(title);
        AutomationProperties.SetName(password, prompt);
        var error = Label("");
        var submit = new Button { Content = confirm, IsDefault = true };
        submit.Classes.Add(destructive ? "danger" : "accent");
        var cancel = new Button { Content = Ui.Text("Отмена"), IsCancel = true };
        cancel.Click += (_, _) => dialog.Close(false);
        var panel = new StackPanel { Margin = new Thickness(24), Spacing = 12 };
        if (description != null) panel.Children.Add(Label(description));
        var heading = Label(prompt);
        panel.Children.Add(heading);
        panel.Children.Add(password);
        if (fields != null) foreach (var field in fields) panel.Children.Add(field);
        if (confirmation != null)
        {
            submit.IsEnabled = false;
            confirmation.IsCheckedChanged += (_, _) => submit.IsEnabled = confirmation.IsChecked == true;
        }
        panel.Children.Add(error);
        panel.Children.Add(Row(submit, cancel));
        dialog.Content = panel;
        async Task Submit()
        {
            if (pendingSystemLock || !submit.IsEnabled) return;
            var entered = password.Text ?? "";
            password.Text = "";
            try
            {
                var result = authenticate(entered);
                if (!result.IsCompleted) submit.IsEnabled = password.IsEnabled = false;
                try { await result; }
                finally { submit.IsEnabled = password.IsEnabled = true; }
                if (!dialog.IsVisible || pendingSystemLock) return;
                dialog.Close(true);
                return;
            }
            catch (OperationCanceledException) { if (dialog.IsVisible) dialog.Close(false); return; }
            catch (System.Security.Cryptography.CryptographicException)
            { error.Text = Ui.Text("Не удалось открыть контейнер. Проверьте мастер-пароль."); }
            catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException or InvalidDataException)
            { error.Text = ex.Message; }
            password.Focus();
        }
        submit.Click += async (_, _) => await Submit();
        dialog.Opened += (_, _) => Dispatcher.UIThread.Post(() => password.Focus(), DispatcherPriority.Input);
        var previous = pinDialog;
        pinDialog = dialog;
        try { return await dialog.ShowDialog<bool>(owner ?? this); }
        finally { password.Text = ""; pinDialog = previous; }
    }

    private async Task<bool> ConfirmProtection()
    {
        var hardware = await hardwareAvailable();
        if (pendingSystemLock) return false;
        if (hardware) return true;
        var dialog = PinWindow(Ui.Text(OperatingSystem.IsMacOS() ? "Защита без Secure Enclave" : "Защита без TPM"));
        var message = OperatingSystem.IsMacOS()
            ? Ui.Text("Secure Enclave недоступен. При быстрой блокировке Studio зашифрует ключ сеанса программно средствами macOS.")
            : OperatingSystem.IsLinux()
            ? Ui.Text("Studio не удалось использовать TPM. При быстрой блокировке ключ сеанса будет храниться в связке ключей ядра Linux.")
            : Ui.Text("Studio не удалось использовать TPM. Ключ сеанса будет защищён средствами памяти Windows.");
        var confirm = new Button { Content = Ui.Text("Подтверждаю") };
        var cancel = new Button { Content = Ui.Text("Отмена"), IsCancel = true };
        confirm.Click += (_, _) => dialog.Close(!pendingSystemLock);
        cancel.Click += (_, _) => dialog.Close(false);
        dialog.Content = new StackPanel { Margin = new Thickness(24), Spacing = 12, Children =
        {
            Label(message), Label(Ui.Text("При быстрой блокировке ключ сеанса слабее защищён от извлечения. Файл контейнера по-прежнему зашифрован мастер-паролем.")),
            Row(confirm, cancel)
        }};
        pinDialog = dialog;
        try { return await dialog.ShowDialog<bool>(this) && !pendingSystemLock; }
        finally { pinDialog = null; }
    }

    private static TextBox MasterInput() => new() { PasswordChar = '●', IsUndoEnabled = false };

    private async Task ChangeMasterPassword()
    {
        if (!await ConfirmProtection()) { status.Text = ""; return; }
        var next = MasterInput();
        var repeat = MasterInput();
        try
        {
            var changed = await ConfirmCredential(Ui.Text("Изменить мастер-пароль"), Ui.Text("Текущий мастер-пароль"),
                Ui.Text("Сохранить"), MasterInput(), current =>
                {
                    if (next.Text != repeat.Text) throw new InvalidOperationException(Ui.Text("Пароли должны совпадать."));
                    if (recovery.Count != 0) throw new InvalidOperationException(Ui.Text("Сначала разблокируйте хранилище и сохраните черновики."));
                    manager.ChangeMasterPassword(current, next.Text ?? "");
                }, fields: [Labeled(Ui.Text("Новый мастер-пароль (минимум 12 символов)"), next),
                    Labeled(Ui.Text("Повторите новый пароль"), repeat)]);
            if (pendingSystemLock) return;
            Settings();
            if (changed) status.Text = Ui.Text("Мастер-пароль изменён.");
        }
        finally { next.Text = repeat.Text = ""; }
    }

    private async Task ConfigureSecretPin(bool enabled)
    {
        var saved = await ConfirmCredential(enabled ? Ui.Text("Включить разблокировку секретов по PIN") : Ui.Text("Отключить разблокировку секретов по PIN"), Ui.Text("Мастер-пароль контейнера"),
            enabled ? Ui.Text("Включить") : Ui.Text("Отключить"), MasterInput(), entered =>
            {
                if (manager.IsOpen) manager.ConfirmMasterPassword(entered);
                else manager.Unlock(entered);
                if (manager.UsePinForSecrets != enabled) manager.SetUsePinForSecrets(enabled);
            });
        if (pendingSystemLock) return;
        Settings();
        if (saved) status.Text = enabled ? Ui.Text("Разблокировка секретов по PIN включена.") : Ui.Text("Разблокировка секретов по PIN отключена.");
    }

    private static Grid PinDots(TextBox input, TextBlock heading)
    {
        input.HorizontalContentAlignment = HorizontalAlignment.Center;
        input.Foreground = Brushes.Transparent;
        input.CaretBrush = Brushes.Transparent;
        input.SelectionForegroundBrush = Brushes.Transparent;
        input.SelectionBrush = Brushes.Transparent;
        var dots = new TextBlock { FontSize = 23, IsHitTestVisible = false,
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        var entry = new Grid { Width = 210, Height = 50, HorizontalAlignment = HorizontalAlignment.Left, Children = { input, dots } };
        void DrawDots()
        {
            int length = input.MaxLength;
            var count = input.Text?.Length ?? 0;
            dots.Text = string.Join(" ", Enumerable.Range(0, length).Select(i => i < count ? "●" : "○"));
            AutomationProperties.SetName(input, string.Format(Ui.Text("{0}. Введено {1} из {2}."), heading.Text, count, length));
        }
        DrawDots();
        input.PropertyChanged += (_, e) =>
        {
            if (e.Property == TextBox.TextProperty || e.Property == TextBox.MaxLengthProperty) DrawDots();
        };
        heading.PropertyChanged += (_, e) => { if (e.Property == TextBlock.TextProperty) DrawDots(); };
        return entry;
    }

    private async Task SetupPin(bool change)
    {
        if (!await ConfirmProtection()) { status.Text = ""; return; }
        var dialog = PinWindow(change ? Ui.Text("Изменить PIN Studio") : Ui.Text("Включить PIN Studio"));
        var panel = new StackPanel { Margin = new Thickness(24), Spacing = 12 };
        dialog.Content = panel;
        var current = PinInput();
        if (change) { panel.Children.Add(Label(Ui.Text("Текущий PIN"))); panel.Children.Add(current); }
        int length = 4;
        var four = new RadioButton { Content = Ui.Text("4 цифры"), GroupName = "length", IsChecked = length == 4 };
        var six = new RadioButton { Content = Ui.Text("6 цифр"), GroupName = "length", IsChecked = length == 6 };
        var lengths = Row(four, six);
        var step = Label(Ui.Text("Шаг 1 из 2"), 14);
        step.Classes.Add("secondary");
        var heading = Label(string.Format(Ui.Text("Придумайте PIN из {0} цифр"), length), 20);
        var input = PinInput();
        input.MaxLength = length;
        var entry = PinDots(input, heading);
        string? first = null;
        void SetLength(int digits)
        {
            length = digits;
            input.Text = ""; input.MaxLength = length;
            heading.Text = string.Format(Ui.Text("Придумайте PIN из {0} цифр"), length);
        }
        four.IsCheckedChanged += (_, _) => { if (four.IsChecked == true) SetLength(4); };
        six.IsCheckedChanged += (_, _) => { if (six.IsChecked == true) SetLength(6); };
        var error = Label("");
        var next = new Button { Content = Ui.Text("Далее"), IsDefault = true, MinHeight = 38 };
        next.Classes.Add("accent");
        var cancel = new Button { Content = Ui.Text("Отмена"), IsCancel = true, MinHeight = 38 };
        cancel.Click += (_, _) => dialog.Close(false);
        void Submit()
        {
            var entered = input.Text ?? "";
            input.Text = "";
            Dispatcher.UIThread.Post(() => input.Focus());
            if (entered.Length != length || !entered.All(char.IsAsciiDigit))
                throw new InvalidOperationException(string.Format(Ui.Text("Введите ровно {0} цифр."), length));
            if (first == null)
            {
                first = entered;
                lengths.IsVisible = false;
                step.Text = Ui.Text("Шаг 2 из 2");
                heading.Text = string.Format(Ui.Text("Повторите PIN из {0} цифр"), length);
                next.Content = change ? Ui.Text("Сохранить PIN") : Ui.Text("Включить PIN");
                error.Text = "";
                return;
            }
            if (first != entered)
            {
                first = null; lengths.IsVisible = true;
                step.Text = Ui.Text("Шаг 1 из 2"); heading.Text = string.Format(Ui.Text("Придумайте PIN из {0} цифр"), length);
                next.Content = Ui.Text("Далее");
                throw new InvalidOperationException(Ui.Text("PIN не совпали. Введите новый PIN ещё раз."));
            }
            if (pendingSystemLock) return;
            if (change) manager.UpdatePin(current.Text ?? "", entered);
            else manager.EnablePin(entered);
            dialog.Close(true);
        }
        next.Click += (_, _) =>
        {
            try { Submit(); }
            catch (Exception ex) when (ex is InvalidOperationException or IOException or UnauthorizedAccessException)
            { error.Text = ex.Message; }
        };
        foreach (var control in new Control[] { step, heading, lengths, entry, error, Row(next, cancel) })
            panel.Children.Add(control);
        pinDialog = dialog;
        dialog.Opened += (_, _) => (change ? current : input).Focus();
        try
        {
            var saved = await dialog.ShowDialog<bool>(this);
            if (!pendingSystemLock && saved) { Settings(); status.Text = Ui.Text("PIN сохранён."); }
            else status.Text = "";
        }
        finally { first = null; input.Text = current.Text = ""; pinDialog = null; }
    }

    private void AddHelloControl(StackPanel controls)
    {
        if (!WindowsHello.Supported) return;
        bool enabled = manager.HelloEnabled;
        var hello = ConfirmedSwitch(WindowsHello.Name, enabled, () =>
        {
            HelloSettings(enabled);
            return Task.CompletedTask;
        });
        hello.IsEnabled = false;
        controls.Children.Add(SettingRow(WindowsHello.Name, hello, manager.HasPin ? null : Ui.Text("Сначала настройте PIN Studio.")));
        if (!manager.HasPin) { ToolTip.SetTip(hello, Ui.Text("Сначала настройте PIN Studio")); return; }
        if (enabled) hello.IsEnabled = true;
        else _ = CheckHelloAvailability(hello);
    }

    private static async Task CheckHelloAvailability(Button button)
    {
        var reason = await WindowsHello.UnavailableReason();
        button.IsEnabled = reason == null;
        if (reason != null) ToolTip.SetTip(button, reason);
    }

    private void HelloSettings(bool enabled)
    {
        Page(Ui.Text(enabled ? "Отключить Windows Hello" : "Подключить Windows Hello").Replace("Windows Hello", WindowsHello.Name));
        var current = PinInput();
        Card(Label(Ui.Text("Текущий PIN Studio")), current, Row(Action(enabled ? Ui.Text("Отключить") : Ui.Text("Подключить"), async () =>
        {
            var pin = current.Text ?? "";
            current.Text = "";
            if (!enabled) await WindowsHello.Verify(TryGetPlatformHandle()?.Handle ?? 0, Ui.Text("Подключите Windows Hello к Skopka Studio").Replace("Windows Hello", WindowsHello.Name));
            if (pendingSystemLock) return;
            manager.UpdatePin(pin, pin, !enabled);
            Settings();
            status.Text = Ui.Text(enabled ? "Windows Hello отключён." : "Windows Hello подключён.").Replace("Windows Hello", WindowsHello.Name);
        }, "accent"), CancelSettings()));
    }
}
