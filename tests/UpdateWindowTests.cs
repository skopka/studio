using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Interactivity;
using Avalonia.Media.Imaging;
using Avalonia.Styling;
using Avalonia.VisualTree;
using Skopka.Studio;

internal static class UpdateWindowTests
{
    private sealed class Feed(string mode) : HttpMessageHandler
    {
        internal int Checks, Downloads;
        internal bool Cancelled;
        internal readonly byte[] Bytes = "test data, never executed"u8.ToArray();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            if (request.RequestUri.Host == "api.github.com")
            {
                Checks++;
                if (mode == "offline") throw new HttpRequestException();
                if (mode == "exit")
                {
                    try { await Task.Delay(Timeout.Infinite, token); }
                    finally { Cancelled = true; }
                }
                var name = StudioUpdates.PlatformInstaller;
                var tag = mode == "current" ? "v0.0.1" : "v99.1.2";
                var digest = mode == "manual" ? null : "sha256:" + Convert.ToHexString(SHA256.HashData(Bytes));
                return new(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(new {
                    draft = false, prerelease = false, tag_name = tag, assets = new[] { new { name, state = "uploaded", digest } }
                })) };
            }
            Downloads++;
            if (mode == "cancel")
            {
                try { await Task.Delay(Timeout.Infinite, token); }
                finally { Cancelled = true; }
            }
            return new(HttpStatusCode.OK) { Content = new ByteArrayContent(mode == "damaged" ? [0] : Bytes) };
        }
    }

    internal static async Task Check(IClassicDesktopStyleApplicationLifetime desktop, string directory)
    {
        async Task Until(Func<bool> done, string reason)
        {
            for (int i = 0; i < 160; i++) { await Task.Delay(35); if (done()) return; }
            throw new Exception(reason);
        }
        var portable = !File.Exists(Path.Combine(AppContext.BaseDirectory, "studio.install"));
        foreach (var settings in new[] { false, true })
        foreach (var mode in new[] { "current", "offline", "exit", "later", "manual", "portable", "dirty", "cancel", "damaged", "unsigned", "launch-error", "install" })
        {
            if (portable && mode is ("dirty" or "cancel" or "damaged" or "unsigned" or "launch-error" or "install")) continue;
            if (!portable && mode == "portable" || !settings && mode == "dirty") continue;
            var feed = new Feed(mode);
            using var client = new HttpClient(feed);
            var profile = Path.Combine(directory, settings ? "settings" : "startup", mode);
            var window = new StudioWindow(new SecretManager(Path.Combine(profile, "vault.bin")), profile)
            {
                UpdateClient = client, ShowInTaskbar = false, RequestedThemeVariant = mode == "later" ? ThemeVariant.Light : ThemeVariant.Dark
            };
            int launches = 0;
            string path = null;
            var opened = new List<Uri>();
            if (mode != "unsigned")
                window.UpdateLauncher = (file, _) =>
                {
                    path = file;
                    if (mode == "launch-error") throw new InvalidOperationException();
                    launches++;
                    return Task.CompletedTask;
                };
            window.OpenRelease = uri => { opened.Add(uri); return Task.FromResult(true); };
            if (!settings) window.EnableStartupUpdateCheck();
            window.Show();
            void Navigate(string page) => window.GetVisualDescendants().OfType<Button>().Single(b =>
                Avalonia.Automation.AutomationProperties.GetName(b) == page).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            TextBox Editor() => window.GetVisualDescendants().OfType<TextBox>().Single(b =>
                Avalonia.Automation.AutomationProperties.GetName(b) == "JSON");
            if (settings)
            {
                if (mode == "dirty")
                {
                    Navigate("Конфигурация");
                    await Task.Delay(150);
                    Editor().Text = "draft";
                    await Task.Delay(250);
                }
                Navigate("Настройки");
                await Task.Delay(100);
                window.GetVisualDescendants().OfType<Button>().Single(b => Equals(b.Content, "Проверить обновления"))
                    .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            }
            Window Popup() => desktop.Windows.SingleOrDefault(w => w.Owner == window && w.IsVisible);
            await Until(() => feed.Checks > 0, "Startup check not sent");
            if (mode == "dirty")
            {
                if (Popup() != null || feed.Downloads != 0 || !window.GetVisualDescendants().OfType<TextBlock>()
                    .Any(t => t.Text == "Сохраните изменения перед установкой обновления." && t.Classes.Contains("error")))
                    throw new Exception("Update allowed with an unsaved draft");
                Navigate("Конфигурация");
                await Task.Delay(150);
                if (Editor().Text != "draft") throw new Exception("Update discarded draft");
                Editor().Text = "";
                await Task.Delay(250);
                window.Close();
                continue;
            }
            if (mode is "exit" or "current" or "offline")
            {
                await Task.Delay(100);
                if (Popup() != null) throw new Exception("Unwanted startup dialog");
                window.Close();
                if (mode == "exit") await Until(() => feed.Cancelled, "Pending check survived exit");
                continue;
            }
            await Until(() => Popup() != null, "Missing update prompt");
            var prompt = Popup();
            Button ButtonFor(string caption) => prompt.GetVisualDescendants().OfType<Button>().Single(b => Equals(b.Content, caption));
            void Click(string caption) => ButtonFor(caption).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            if (feed.Downloads != 0 || !prompt.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text.Contains("99.1.2")))
                throw new Exception("No version or unsolicited download");
            var manual = portable || mode == "manual";
            var primary = ButtonFor(manual ? "Открыть на GitHub" : "Установить");
            var later = ButtonFor("Позже");
            if (!primary.IsVisible || primary.Parent != later.Parent || Grid.GetColumn(primary) != 0 || Grid.GetColumn(later) != 1)
                throw new Exception("Expected primary action on the left and Later on the right");
            if (primary is HyperlinkButton || !primary.Classes.Contains("accent"))
                throw new Exception("Expected an accent button");
            if (manual && prompt.GetVisualDescendants().OfType<Button>().Any(b => Equals(b.Content, "Установить")))
                throw new Exception("Unexpected installation option");
            if (mode is "later" or "install" && Environment.GetEnvironmentVariable("STUDIO_TEST_PREVIEW") == "1")
            {
                await Task.Delay(150);
                using var bitmap = new RenderTargetBitmap(PixelSize.FromSize(prompt.Bounds.Size, 1));
                bitmap.Render(prompt);
                bitmap.Save(Path.Combine(AppContext.BaseDirectory, $"update-{mode}.png"));
            }
            if (mode == "later") Click("Позже");
            else if (manual) Click("Открыть на GitHub");
            else
            {
                Click("Установить");
                if (mode == "cancel")
                {
                    await Until(() => feed.Downloads == 1, "Missing download");
                    Click("Отмена");
                    await Until(() => feed.Cancelled, "Transfer not cancelled");
                }
                if (mode is "damaged" or "unsigned" or "launch-error")
                {
                    await Until(() => prompt.GetVisualDescendants().OfType<HyperlinkButton>().Any(b => b.IsVisible), "Missing failure notice");
                    Click("Позже");
                }
            }
            await Until(() => Popup() == null, "Dialog did not close");
            if (manual && mode != "later" ? opened.Single().AbsoluteUri != StudioUpdates.Repository + "/releases/tag/v99.1.2" : opened.Count != 0)
                throw new Exception("Unexpected GitHub navigation");
            if (mode == "install")
            {
                await Until(() => !window.IsVisible, "Studio did not exit after handoff");
                if (launches != 1 || feed.Downloads != 1 || Path.GetFileName(path) != StudioUpdates.PlatformInstaller ||
                    !Path.GetFileName(Path.GetDirectoryName(path)).StartsWith("skopka-update-") ||
                    !File.ReadAllBytes(path).SequenceEqual(feed.Bytes)) throw new Exception("Unexpected installation handoff");
                File.Delete(path);
                Directory.Delete(Path.GetDirectoryName(path));
            }
            else
            {
                if (mode == "launch-error" && (path == null || File.Exists(path) || Directory.Exists(Path.GetDirectoryName(path))))
                    throw new Exception("Failed installer left temporary files");
                if (!window.IsVisible || launches != 0 || (mode == "later" || manual) && feed.Downloads != 0)
                    throw new Exception("Installation without consent or with bad data");
                window.Close();
            }
            if (feed.Checks != 1) throw new Exception("Repeated startup check");
        }
        Console.WriteLine(portable
            ? "PASS: Portable startup and settings, offline, cancellation, GitHub release link, Later and no installer"
            : "PASS: installed startup and settings, protected drafts, signature rejection, offline, cancellation, Later, GitHub fallback, corruption and verified installer handoff");
    }
}
