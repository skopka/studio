using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Threading;

namespace Skopka.Studio;

internal sealed partial class StudioWindow
{
    private CancellationTokenSource? startupCheck;

    internal void EnableStartupUpdateCheck(Action<string>? launchInstaller = null, Func<Uri, Task<bool>>? openRelease = null)
    {
        Opened += CheckOnce;
        Closed += (_, _) => startupCheck?.Cancel();

        async void CheckOnce(object? sender, EventArgs args)
        {
            Opened -= CheckOnce;
            using var cancel = new CancellationTokenSource();
            startupCheck = cancel;
            try
            {
                // Allow the first frame to render. Offline and up-to-date launches stay silent.
                await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
                var update = await StudioUpdates.Check(UpdateClient, cancel.Token);
                if (update.IsError || update.Release == null || cancel.IsCancellationRequested) return;
                // Never cover another dialog or interrupt an edit with a request to quit.
                while (busy || pinDialog != null || pendingSystemLock || WindowState == WindowState.Minimized || recovery.Count > 0 ||
                    hasChanges?.Invoke() == true || AllTabSets.Any(set => set.Open.Any(t => t.Dirty)))
                    await Task.Delay(400, cancel.Token);
                if (!IsVisible || cancel.IsCancellationRequested) return;
                var launched = false;
                var previous = status.Text;
                var error = status.Classes.Contains("error");
                await RunAction(async () =>
                {
                    SetStatus(previous ?? "", error);
                    launched = await OfferUpdate(update, launchInstaller ?? LaunchInstaller, openRelease);
                });
                if (launched && IsVisible) Close();
            }
            catch (OperationCanceledException) when (cancel.IsCancellationRequested) { }
            finally { startupCheck = null; }
        }
    }

    private static void LaunchInstaller(string path)
    {
        using var process = Process.Start(new ProcessStartInfo(path)
        {
            UseShellExecute = true, WorkingDirectory = Path.GetDirectoryName(path)!
        });
    }

    private async Task<bool> OfferUpdate(StudioUpdates.Result update, Action<string> launch, Func<Uri, Task<bool>>? openRelease)
    {
        var dialog = PinWindow(Ui.Text("Обновление Skopka Studio"));
        dialog.Width = 456;
        var title = Label(update.Message, 21);
        title.FontWeight = FontWeight.SemiBold;
        var version = Label(string.Format(Ui.Text("Установлена версия {0}."), StudioUpdates.DisplayVersion), 14);
        version.Classes.Add("secondary");
        var canInstall = StudioUpdates.Installer != null && update.Package != null && update.Digest != null;
        var explanation = Label(Ui.Text(canInstall
            ? "Studio скачает и проверит обновление, откроет установщик и закроется."
            : StudioUpdates.Installer == null
                ? "Скачайте архив Portable со страницы релиза на GitHub и распакуйте его в отдельную папку."
                : "Для ручной установки откроется страница релиза на GitHub."));
        var caption = Ui.Text(canInstall ? "Установить" : "Открыть на GitHub");
        var primary = DialogButton(caption, "accent");
        var later = DialogButton(Ui.Text("Позже"));
        later.IsCancel = true;
        var progress = new ProgressBar { IsIndeterminate = true, IsVisible = false, Height = 4 };
        var notice = ErrorLabel("", 14);
        notice.IsVisible = false;
        var release = new HyperlinkButton { Content = Ui.Text("Открыть релиз"), NavigateUri = update.Release, IsVisible = false };
        dialog.Content = new StackPanel
        {
            Margin = new Thickness(24), Spacing = 16,
            Children =
            {
                new StackPanel { Spacing = 4, Children = { title, version } },
                explanation, progress, notice, release, Pair(primary, later)
            }
        };
        using var stop = new CancellationTokenSource();
        dialog.Opened += (_, _) => later.Focus();
        later.Click += (_, _) => dialog.Close(false);
        primary.Click += async (_, _) =>
        {
            if (!primary.IsEnabled || pendingSystemLock || stop.IsCancellationRequested) return;
            notice.IsVisible = false;
            primary.IsEnabled = false;
            try
            {
                if (!canInstall)
                {
                    var opened = openRelease != null
                        ? await openRelease(update.Release!)
                        : await dialog.Launcher.LaunchUriAsync(update.Release!);
                    if (!opened) throw new InvalidOperationException();
                    if (dialog.IsVisible) dialog.Close(false);
                    return;
                }
                progress.IsVisible = true;
                primary.Content = Ui.Text("Загрузка…");
                later.Content = Ui.Text("Отмена");
                await DownloadAndLaunch(UpdateClient, update, launch, stop.Token);
                dialog.Close(true);
            }
            catch (Exception) when (stop.IsCancellationRequested) { }
            catch (Exception)
            {
                notice.Text = Ui.Text("Не удалось открыть обновление. Повторите попытку или откройте релиз на GitHub.");
                notice.IsVisible = true;
                release.IsVisible = true;
            }
            finally
            {
                progress.IsVisible = false;
                primary.Content = caption;
                later.Content = Ui.Text("Позже");
                primary.IsEnabled = true;
            }
        };
        pinDialog = dialog;
        try { return await dialog.ShowDialog<bool>(this); }
        finally
        {
            stop.Cancel();
            pinDialog = null;
        }
    }

    private static async Task DownloadAndLaunch(HttpClient client, StudioUpdates.Result update,
        Action<string> launch, CancellationToken token)
    {
        // The feed can select a version, never a local filename or a command line.
        var name = StudioUpdates.Installer ?? throw new InvalidDataException();
        if (update.Package?.Segments.LastOrDefault() != name) throw new InvalidDataException();
        var directory = Directory.CreateTempSubdirectory("skopka-update-");
        var path = Path.Combine(directory.FullName, name);
        try
        {
            await StudioUpdates.Download(client, update, path, token);
            if (OperatingSystem.IsWindows())
                File.WriteAllText(path + ":Zone.Identifier", "[ZoneTransfer]\r\nZoneId=3\r\n");
            token.ThrowIfCancellationRequested();
            launch(path);
        }
        catch
        {
            try { File.Delete(path); directory.Delete(); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            throw;
        }
    }
}
