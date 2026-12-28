using Avalonia.Automation;
using Avalonia.Controls;

namespace Skopka.Studio;

internal sealed partial class StudioWindow
{
    private TrayIcon? trayIcon;
    private bool hiddenInTray;
    private string TrayPreference => Path.Combine(preferences, "close-to-tray.txt");

    private void InitializeTray()
    {
        Opened += (_, _) => hiddenInTray = false;
        Closed += (_, _) => DisableTray();
        sidebarLanguage.Add(() => { if (trayIcon != null) trayIcon.Menu = TrayMenu(); });
        try
        {
            if (File.Exists(TrayPreference) && File.ReadAllText(TrayPreference).Trim() == "1")
                EnableTray();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        { SetStatus(Ui.Text("Системный трей недоступен."), error: true); }
    }

    private void BringStudioForward()
    {
        if (!IsVisible) Show();
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        (pinDialog ?? this).Activate();
    }

    private NativeMenu TrayMenu()
    {
        var open = new NativeMenuItem(Ui.Text("Открыть"));
        open.Click += (_, _) => BringStudioForward();
        var exit = new NativeMenuItem(Ui.Text("Выйти"));
        exit.Click += (_, _) =>
        {
            // Discard and draft prompts need a visible owner. Close() uses the normal exit checks.
            if (busy || pinDialog != null || PendingEdits() != (false, false)) BringStudioForward();
            if (!busy && pinDialog == null) Close();
        };
        return new NativeMenu { Items = { open, exit } };
    }

    private bool EnableTray()
    {
        if (trayIcon != null) return true;
        try
        {
            trayIcon = new TrayIcon { IsVisible = false };
            if (trayIcon.NativeMenuExporter != null)
            {
                trayIcon.Icon = Icon;
                trayIcon.ToolTipText = Title;
                trayIcon.Menu = TrayMenu();
                trayIcon.Clicked += (_, _) => BringStudioForward();
                trayIcon.IsVisible = true;
                return true;
            }
        }
        catch (Exception ex) when (ex is NotSupportedException or InvalidOperationException) { }
        DisableTray();
        SetStatus(Ui.Text("Системный трей недоступен."), error: true);
        return false;
    }

    private void DisableTray()
    {
        hiddenInTray = false;
        trayIcon?.Dispose();
        trayIcon = null;
    }

    private Control TraySetting()
    {
        var title = Ui.Text("При закрытии сворачивать в системный трей");
        var toggle = new ToggleSwitch { IsChecked = trayIcon != null,
            OnContent = Ui.Text("Вкл."), OffContent = Ui.Text("Выкл.") };
        AutomationProperties.SetName(toggle, title);
        toggle.IsCheckedChanged += (_, _) =>
        {
            bool enabled = toggle.IsChecked == true;
            if (enabled == (trayIcon != null)) return;
            if (enabled && !EnableTray()) { toggle.IsChecked = false; return; }
            try
            {
                Directory.CreateDirectory(preferences);
                AtomicFile.WriteText(TrayPreference, enabled ? "1" : "0");
                if (!enabled) DisableTray();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                if (enabled) DisableTray();
                toggle.IsChecked = !enabled;
                SetStatus(Ui.Text("Не удалось сохранить настройку трея."), error: true);
            }
        };
        return SettingRow(title, toggle, Ui.Text("Чтобы завершить работу, выберите «Выйти» в меню значка Studio."));
    }
}
