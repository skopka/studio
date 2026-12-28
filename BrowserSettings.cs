#if WINDOWS
using Avalonia.Controls;
using Microsoft.Win32;

namespace Skopka.Studio;

internal static class BrowserRegistration
{
    private static readonly string[] Keys =
    [
        @"Software\Google\Chrome\NativeMessagingHosts\ru.skopka.studio",
        @"Software\Microsoft\Edge\NativeMessagingHosts\ru.skopka.studio"
    ];

    private static readonly string Manifest = Path.Combine(AppContext.BaseDirectory, "ru.skopka.studio.json");
    internal static readonly string Folder = Path.Combine(AppContext.BaseDirectory, "browser", "extension");

    private static bool Registered(string path)
    {
        using var key = Registry.CurrentUser.OpenSubKey(path);
        return string.Equals(key?.GetValue(null) as string, Manifest, StringComparison.OrdinalIgnoreCase);
    }

    internal static bool Enabled => Keys.Any(Registered);

    internal static void Configure(bool enable)
    {
        if (enable && (!File.Exists(Manifest) || !File.Exists(Path.Combine(Folder, "manifest.json"))))
            throw new FileNotFoundException();
        foreach (var path in Keys)
        {
            if (enable)
            {
                using var key = Registry.CurrentUser.CreateSubKey(path);
                key.SetValue("", Manifest);
            }
            else if (Registered(path))
                Registry.CurrentUser.DeleteSubKey(path, throwOnMissingSubKey: false);
        }
    }
}

internal sealed partial class StudioWindow
{
    private Control BrowserSetting()
    {
        var title = Ui.Text("Расширение для Chrome и Edge");
        bool Failed(Exception ex) => ex is IOException or UnauthorizedAccessException or System.Security.SecurityException;
        var error = Ui.Text("Не удалось настроить подключение к браузеру.");
        bool enabled;
        try { enabled = BrowserRegistration.Enabled; }
        catch (Exception ex) when (Failed(ex)) { return ErrorLabel(error); }
        var toggle = ConfirmedSwitch(title, enabled, async () =>
        {
            if (!enabled && !await ConfirmApi(title, Ui.Text("Срок доступа выбирается отдельно для каждого сайта."))) return;
            try
            {
                manager.ClearBrowserGrants();
                BrowserRegistration.Configure(!enabled);
                Settings();
            }
            catch (Exception ex) when (Failed(ex) || ex is InvalidOperationException)
            {
                Settings();
                SetStatus(error, error: true);
            }
        });
        var help = new StackPanel { Spacing = 5 };
        help.Children.Add(Label(Ui.Text("Включите локальный API и «Пароли и токены». В браузере загрузите распакованное расширение из папки"), 14));
        help.Children.Add(new SelectableTextBlock { Text = BrowserRegistration.Folder, FontSize = 14,
            TextWrapping = Avalonia.Media.TextWrapping.Wrap });
        if (enabled)
        {
            help.Children.Add(Label(Ui.Text("В трее автоподстановка работает до блокировки. Для сохранения нажмите значок в поле пароля и подтвердите действие в Studio."), 14));
            var revoke = Action(Ui.Text("Сбросить доступ сайтов"), () =>
            {
                manager.ClearBrowserGrants();
                SetStatus(Ui.Text("При следующей подстановке Studio запросит подтверждение."));
                return Task.CompletedTask;
            });
            revoke.HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Left;
            help.Children.Add(revoke);
        }
        return SettingRowContent(title, toggle, help);
    }
}
#endif
