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
        IReadOnlyList<Control>? fields = null, CheckBox? confirmation = null, Window? owner = null, bool unlockVault = false) =>
        ConfirmCredentialAsync(title, prompt, confirm, password, value =>
        {
            authenticate(value);
            return Task.CompletedTask;
        }, description, destructive, fields, confirmation, owner, unlockVault);

    private async Task<bool> ConfirmCredentialAsync(string title, string prompt, string confirm,
        TextBox password, Func<string, Task> authenticate, string? description = null, bool destructive = false,
        IReadOnlyList<Control>? fields = null, CheckBox? confirmation = null, Window? owner = null, bool unlockVault = false)
    {
        var dialog = PinWindow(title);
        AutomationProperties.SetName(password, prompt);
        var error = ErrorLabel("");
        var submit = new Button { Content = confirm, IsDefault = true };
        submit.Classes.Add(destructive ? "danger" : "accent");
        var cancel = new Button { Content = Ui.Text("Отмена"), IsCancel = true };
        cancel.Click += (_, _) => dialog.Close(false);
        var panel = new StackPanel { Margin = new Thickness(24), Spacing = 12 };
        if (description != null) panel.Children.Add(Label(description));
        if (unlockVault)
        {
            panel.Children.Add(UnlockHeading(prompt));
            InputTools(password, RevealButton(password));
            password.MinHeight = 40;
            error.TextAlignment = TextAlignment.Center;
        }
        else panel.Children.Add(Label(prompt));
        panel.Children.Add(password);
        if (fields != null) foreach (var field in fields) panel.Children.Add(field);
        if (confirmation != null)
        {
            submit.IsEnabled = false;
            confirmation.IsCheckedChanged += (_, _) => submit.IsEnabled = confirmation.IsChecked == true;
        }
        panel.Children.Add(error);
        panel.Children.Add(unlockVault ? UnlockActions(submit, cancel) : Row(submit, cancel));
        dialog.Content = panel;
        return await ShowCredential(dialog, password, submit, error, authenticate, owner);
    }

    private void SetPinContent(Window dialog, string heading, TextBox input, TextBlock error,
        Control actions, string? description = null)
    {
        var dots = Label("_", 24);
        dots.LetterSpacing = 4;
        Paint(dots, TextBlock.ForegroundProperty, "AccentInk");
        dots.HorizontalAlignment = HorizontalAlignment.Center;
        dots.VerticalAlignment = VerticalAlignment.Center;
        dots.IsHitTestVisible = false;
        input.Opacity = 0;
        input.TextChanged += (_, _) =>
        {
            var length = input.Text?.Length ?? 0;
            dots.Text = length == 0 ? "_" : new string('●', length);
            if (length > 0) error.Text = "";
        };
        var panel = new StackPanel { Margin = new Thickness(24), Spacing = 10, Children = { UnlockHeading(heading) } };
        if (description != null)
        {
            var hint = Label(description, 14);
            hint.TextAlignment = TextAlignment.Center;
            panel.Children.Add(hint);
        }
        panel.Children.Add(new Grid { Height = 48, Children = { input, dots } });
        error.TextAlignment = TextAlignment.Center;
        panel.Children.Add(new Border { MinHeight = 24, Child = error });
        panel.Children.Add(actions);
        dialog.Width = 420;
        dialog.Content = panel;
    }

    private Task<bool> ConfirmSettingsPin(string title, string confirm, Action<string> apply,
        string? description = null, bool destructive = false, string? biometricPrompt = null)
    {
        var dialog = PinWindow(title);
        var input = PinInput();
        var prompt = Ui.Text("Текущий PIN");
        AutomationProperties.SetName(input, prompt);
        var error = ErrorLabel("");
        var submit = new Button { Content = confirm, IsDefault = true };
        submit.Classes.Add(destructive ? "danger" : "accent");
        var cancel = new Button { Content = Ui.Text("Отмена"), IsCancel = true };
        cancel.Click += (_, _) => dialog.Close(false);
        SetPinContent(dialog, prompt, input, error, UnlockActions(submit, cancel), description);
        return ShowCredential(dialog, input, submit, error, async entered =>
        {
            if (!StudioPin.IsValid(entered))
                throw new InvalidOperationException(Ui.Text("Введите PIN от 4 до 8 цифр."));
            if (biometricPrompt != null)
            {
                manager.ConfirmStudioPin(entered);
                await WindowsHello.Verify(dialog.TryGetPlatformHandle()?.Handle ?? 0, biometricPrompt);
                if (pendingSystemLock || !dialog.IsVisible) return;
            }
            apply(entered);
        }, this);
    }

    private async Task<bool> ShowCredential(Window dialog, TextBox password, Button submit, TextBlock error,
        Func<string, Task> authenticate, Window? owner)
    {
        async Task Submit()
        {
            if (pendingSystemLock || !dialog.IsVisible || !submit.IsEnabled) return;
            var entered = password.Text ?? "";
            password.RevealPassword = false;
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
        if (!await ConfirmProtection()) { SetStatus(""); return; }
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
            if (changed) SetStatus(Ui.Text("Мастер-пароль изменён."));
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
        if (saved) SetStatus(enabled ? Ui.Text("Разблокировка секретов по PIN включена.") : Ui.Text("Разблокировка секретов по PIN отключена."));
    }

    private async Task SetupPin(bool change)
    {
        if (!await ConfirmProtection()) { SetStatus(""); return; }
        var title = Ui.Text(change ? "Изменить PIN Studio" : "Включить PIN Studio");
        string? current = null;
        if (change)
        {
            var verified = await ConfirmSettingsPin(title, Ui.Text("Далее"), pin =>
            {
                manager.ConfirmStudioPin(pin);
                current = pin;
            });
            if (pendingSystemLock || !verified) { SetStatus(""); return; }
        }
        var dialog = PinWindow(title);
        var panel = new StackPanel { Margin = new Thickness(24), Spacing = 12 };
        dialog.Content = panel;
        var step = Label(Ui.Text("Шаг 1 из 2"), 14);
        step.Classes.Add("secondary");
        var heading = Label(Ui.Text("Придумайте PIN"), 20);
        var hint = Label(Ui.Text("От 4 до 8 цифр"), 14);
        hint.Classes.Add("secondary");
        var input = PinInput();
        input.Width = 210;
        input.Height = 50;
        input.FontSize = 23;
        input.HorizontalAlignment = HorizontalAlignment.Left;
        input.TextAlignment = TextAlignment.Center;
        AutomationProperties.SetLabeledBy(input, heading);
        AutomationProperties.SetHelpText(input, hint.Text);
        string? first = null;
        var error = ErrorLabel("");
        var next = new Button { Content = Ui.Text("Далее"), IsDefault = true, MinHeight = 38 };
        next.Classes.Add("accent");
        var cancel = new Button { Content = Ui.Text("Отмена"), IsCancel = true, MinHeight = 38 };
        cancel.Click += (_, _) => dialog.Close(false);
        void Submit()
        {
            var entered = input.Text ?? "";
            input.Text = "";
            Dispatcher.UIThread.Post(() => input.Focus());
            if (!StudioPin.IsValid(entered))
                throw new InvalidOperationException(Ui.Text("Введите PIN от 4 до 8 цифр."));
            if (first == null)
            {
                first = entered;
                step.Text = Ui.Text("Шаг 2 из 2");
                heading.Text = Ui.Text("Повторите PIN");
                next.Content = change ? Ui.Text("Сохранить PIN") : Ui.Text("Включить PIN");
                error.Text = "";
                return;
            }
            if (first != entered)
            {
                first = null;
                step.Text = Ui.Text("Шаг 1 из 2");
                heading.Text = Ui.Text("Придумайте PIN");
                next.Content = Ui.Text("Далее");
                throw new InvalidOperationException(Ui.Text("PIN не совпали. Введите новый PIN ещё раз."));
            }
            if (pendingSystemLock) return;
            if (current != null) manager.UpdatePin(current, entered);
            else manager.EnablePin(entered);
            dialog.Close(true);
        }
        next.Click += (_, _) =>
        {
            try { Submit(); }
            catch (Exception ex) when (ex is InvalidOperationException or IOException or UnauthorizedAccessException)
            { error.Text = ex.Message; }
        };
        foreach (var control in new Control[] { step, heading, hint, input, error, Row(next, cancel) })
            panel.Children.Add(control);
        pinDialog = dialog;
        dialog.Opened += (_, _) => input.Focus();
        try
        {
            var saved = await dialog.ShowDialog<bool>(this);
            if (!pendingSystemLock && saved) { Settings(); SetStatus(Ui.Text("PIN сохранён.")); }
            else SetStatus("");
        }
        finally { first = current = null; input.Text = ""; pinDialog = null; }
    }

    private void AddHelloControl(StackPanel controls)
    {
        if (!WindowsHello.Supported) return;
        bool enabled = manager.HelloEnabled;
        var hello = ConfirmedSwitch(WindowsHello.Name, enabled, () => HelloSettings(enabled));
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

    private async Task HelloSettings(bool enabled)
    {
        var title = Ui.Text(enabled ? "Отключить Windows Hello" : "Подключить Windows Hello").Replace("Windows Hello", WindowsHello.Name);
        var prompt = enabled ? null : Ui.Text("Подключите Windows Hello к Skopka Studio").Replace("Windows Hello", WindowsHello.Name);
        var saved = await ConfirmSettingsPin(title, Ui.Text(enabled ? "Отключить" : "Подключить"),
            pin => manager.UpdatePin(pin, pin, !enabled), biometricPrompt: prompt);
        if (pendingSystemLock) return;
        if (!saved) { SetStatus(""); return; }
        Settings();
        SetStatus(Ui.Text(enabled ? "Windows Hello отключён." : "Windows Hello подключён.").Replace("Windows Hello", WindowsHello.Name));
    }
}
