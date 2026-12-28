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
        internal readonly TaskCompletionSource Ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly byte[] Bytes = "test data, never executed"u8.ToArray();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            if (request.RequestUri.Host == "api.github.com")
            {
                Checks++;
                await Ready.Task.WaitAsync(token);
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
        foreach (var mode in new[] { "current", "offline", "exit", "later", "manual", "portable", "dirty", "locked", "quick", "protected", "no-vault", "blocked", "cancel", "damaged", "unsigned", "launch-error", "install" })
        {
            bool draft = mode is "dirty" or "locked" or "quick" or "protected" or "no-vault" or "blocked";
            if (portable && (draft || mode is "cancel" or "damaged" or "unsigned" or "launch-error" or "install")) continue;
            if (!portable && mode == "portable" || !settings && draft && mode != "dirty") continue;
            var feed = new Feed(mode);
            using var client = new HttpClient(feed);
            var profile = Path.Combine(directory, settings ? "settings" : "startup", mode);
            var vault = Path.Combine(profile, "vault.bin");
            var index = Path.Combine(profile, "configuration-tabs.json");
            var source = Path.Combine(profile, "original.json");
            const string text = "unsaved-draft-943";
            const string password = "temporary test password";
            using var manager = new SecretManager(vault);
            if (draft)
            {
                Directory.CreateDirectory(profile);
                File.WriteAllText(Path.Combine(profile, "prompt-on-startup.txt"), "0");
                File.WriteAllText(source, "{}");
                File.WriteAllText(index, JsonSerializer.Serialize(new { Files = new[] { source }, Active = source }));
                if (mode != "no-vault") manager.Create(password);
                if (mode == "quick") { manager.EnablePin("1234"); manager.SetUsePinForSecrets(true); manager.LockScreen(); }
                if (mode == "locked") manager.Lock();
            }
            var window = new StudioWindow(manager, profile)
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
                    if (draft)
                    {
                        using var session = JsonDocument.Parse(File.ReadAllBytes(index));
                        var id = session.RootElement.GetProperty("Drafts")[0].GetProperty("Id").GetGuid();
                        if (manager.IsOpen && manager.LoadDraft(id)?.Text != text || mode == "protected" && manager.IsOpen)
                            throw new Exception("Draft was not checkpointed before handoff");
                    }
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
            if (draft)
            {
                Navigate("Конфигурация");
                await Until(() => window.GetVisualDescendants().OfType<TextBox>().Any(b => b.Text == "{}"), "Missing source");
                await Until(() => Editor().IsFocused, "Editor not initialized");
                Editor().Text = text;
                Editor().CaretIndex = 5;
                await Task.Delay(200);
                if (mode == "protected") { window.OnComputerLocked(); window.OnComputerUnlocked(); await Task.Delay(180); }
            }
            feed.Ready.SetResult();
            if (settings)
            {
                Navigate("Настройки");
                await Task.Delay(100);
                window.GetVisualDescendants().OfType<Button>().Single(b => Equals(b.Content, "Проверить обновления"))
                    .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            }
            Window Popup() => desktop.Windows.SingleOrDefault(w => w.Owner == window && w.IsVisible);
            await Until(() => feed.Checks > 0, "Startup check not sent");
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
                if (mode is "no-vault" or "blocked")
                {
                    using (mode == "blocked" ? File.Open(index, FileMode.Open, FileAccess.Read, FileShare.None) : null)
                    {
                        Click("Установить");
                        await Until(() => prompt.GetVisualDescendants().OfType<TextBlock>().Any(t =>
                            t.IsVisible && t.Classes.Contains("error")), "Missing draft failure notice");
                        if (launches != 0 || feed.Downloads != 0) throw new Exception("Unsafe installation");
                    }
                    Click("Позже");
                    await Until(() => Popup() == null, "Update prompt still open");
                    Navigate("Конфигурация");
                    await Task.Delay(200);
                    if (Editor().Text != text) throw new Exception("Failed preflight lost the draft");
                    if (!manager.Exists) manager.Create(password);
                    window.Close();
                    continue;
                }
                Click("Установить");
                if (mode is "locked" or "quick")
                {
                    Window Unlock() => desktop.Windows.SingleOrDefault(w => w.Owner == prompt && w.IsVisible);
                    await Until(() => Unlock() != null, "No unlock before saving");
                    void Submit(string name) => Unlock().GetVisualDescendants().OfType<Button>().Single(b => Equals(b.Content, name))
                        .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    Submit("Отмена");
                    await Until(() => Unlock() == null && primary.IsEnabled, "Cannot retry unlock");
                    if (launches != 0 || feed.Downloads != 0 || manager.IsOpen) throw new Exception("Cancelled unlock proceeded");
                    Click("Установить");
                    await Until(() => Unlock() != null, "No unlock on retry");
                    Unlock().GetVisualDescendants().OfType<TextBox>().Single().Text = mode == "quick" ? "1234" : password;
                    if (mode == "locked") Submit("Открыть");
                }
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
            if (mode == "install" || draft)
            {
                await Until(() => !window.IsVisible, "Studio did not exit after handoff");
                if (launches != 1 || feed.Downloads != 1 || Path.GetFileName(path) != StudioUpdates.PlatformInstaller ||
                    !Path.GetFileName(Path.GetDirectoryName(path)).StartsWith("skopka-update-") ||
                    !File.ReadAllBytes(path).SequenceEqual(feed.Bytes)) throw new Exception("Unexpected installation handoff");
                File.Delete(path);
                Directory.Delete(Path.GetDirectoryName(path));
                if (draft)
                {
                    if (File.ReadAllText(source) != "{}" || File.ReadAllText(index).Contains(text) ||
                        File.ReadAllText(vault).Contains(text)) throw new Exception("Plaintext or source overwrite");
                    using var reopened = new SecretManager(vault);
                    reopened.Unlock(password);
                    window = new StudioWindow(reopened, profile) { ShowInTaskbar = false };
                    window.Show();
                    Navigate("Конфигурация");
                    await Until(() => window.GetVisualDescendants().OfType<TextBox>().Any(t => t.Text == text), "Draft lost after update");
                    await Task.Delay(200);
                    if (Editor().CaretIndex != 5) throw new Exception($"Caret lost after update {Editor().CaretIndex} in {mode}");
                    window.Close();
                    Console.WriteLine($"PASS: encrypted update draft and restart {mode}, settings={settings}");
                }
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
