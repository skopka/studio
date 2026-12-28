#if WINDOWS
using System.Diagnostics;
using System.Text.Json;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.VisualTree;
using Skopka.Studio;

internal static class BrowserTests
{
    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern nint SendMessageW(nint window, uint message, nint reason, nint data);

    internal static async Task Check(SecretManager manager, Func<Window> active, Action<string> click, string master)
    {
        const string origin = "https://login.example.test";
        const string url = "HTTPS://Login.Example.Test:443/signin?return=1";
        var target = new ApiTarget("browser", Origin: origin);
        var request = new PasswordRequest(Guid.NewGuid(), null, null, null, false, target);
        var write = target with { Kind = "browserSave", Automatic = false, Entry = new("test", "sample") };
        if (!(request with { Target = write }).Valid ||
            (request with { Target = write with { Automatic = true } }).Valid ||
            (request with { Target = write with { Entry = new("test", "") } }).Valid ||
            (request with { Target = write with { Kind = "browserAccounts" } }).Valid ||
            (request with { Target = write with { Origin = origin + "/x" } }).Valid)
            throw new Exception("Invalid save selector validation");
        var select = target with { Kind = "browserSelect", Id = Guid.NewGuid(), Ticket = Guid.NewGuid(), Automatic = false };
        if (!request.Valid || BrowserSite.Origin(url) != origin ||
            !(request with { Target = select }).Valid ||
            (request with { Target = select with { Id = null } }).Valid ||
            (request with { Target = select with { Ticket = Guid.Empty } }).Valid ||
            (request with { Target = select with { Kind = "browserAccounts" } }).Valid ||
            (request with { Target = target with { Ticket = Guid.NewGuid() } }).Valid ||
            (request with { Target = new("token", Guid.NewGuid(), Ticket: Guid.NewGuid()) }).Valid ||
            BrowserSite.Origin(origin + ":8443/login") != origin + ":8443" ||
            (request with { Id = Guid.NewGuid() }).Valid || (request with { Credential = true }).Valid ||
            (request with { Target = target with { Path = "/" } }).Valid ||
            (request with { Target = new("token", Guid.NewGuid(), Automatic: true) }).Valid ||
            (request with { Target = new("token", Guid.NewGuid(), Origin: origin) }).Valid)
            throw new Exception("Browser selector isolation");
        foreach (var invalid in new[] { "", "login.example.test", "http://login.example.test", "https://@login.example.test",
            "https://user@login.example.test", "https://login.example.test\\@fake.test", origin + ":443",
            origin + "/", origin + "#fragment", origin + "?query", "https://127.1", origin + "\n" })
            if ((request with { Target = target with { Origin = invalid } }).Valid)
                throw new Exception("Noncanonical browser origin accepted");

        void Save(string name, string address, string login, string value,
            SecretKind kind = SecretKind.Login, DateOnly? expires = null) =>
            manager.SaveEntry(new ProjectSecret(new SecretTitle(Guid.Empty, "Work", name, kind), value)
                { Details = new SecretDetails { Service = address, Login = login, Expires = expires } }, []);
        Save("First", url, "first", "one");
        Save("Second", origin, "второй", "пароль\"🔑");
        Save("Expired", url, "expired", "expired", expires: DateOnly.FromDateTime(DateTime.Today.AddDays(-1)));
        Save("Empty", url, "empty", "");
        Save("Not a login", url, "", "token", SecretKind.Token);
        Save("Password only", origin + ":8443", "", "two");
        if (!manager.BrowserAccounts(origin).Select(a => a.Login).SequenceEqual(["first", "второй"]) ||
            manager.BrowserAccounts(origin + ":8443").Single().Login != "" ||
            manager.BrowserAccounts(origin + ".fake.test").Length != 0 ||
            manager.BrowserAccounts("https://example.test").Length != 0)
            throw new Exception("Browser entry filtering");

        var window = active();
        var tray = window.GetVisualDescendants().OfType<ToggleSwitch>().Single(t =>
            AutomationProperties.GetName(t) == "При закрытии сворачивать в системный трей");
        tray.IsChecked = true;
        if (tray.IsChecked != true) throw new Exception("Tray unavailable");
        void HideStudio() => SendMessageW(window.TryGetPlatformHandle()!.Handle, 0x0010, 0, 0);
        if (Environment.GetCommandLineArgs().Contains("--browser-session"))
        {
            foreach (var edge in new[] { false, true })
            {
                var test = new ProcessStartInfo("node") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true };
                test.ArgumentList.Add("tests/browser-extension.cjs");
                test.ArgumentList.Add(AppContext.BaseDirectory);
                test.ArgumentList.Add("--native-session");
                if (edge) test.ArgumentList.Add("--edge");
                using var browser = Process.Start(test)!;
                var errors = browser.StandardError.ReadToEndAsync();
                try
                {
                    for (int i = 0; i < 600 && active() == window && !browser.HasExited; i++) await Task.Delay(50);
                    var dialog = active();
                    if (dialog == window || !dialog.GetVisualDescendants().OfType<TextBlock>().Any(label => label.Text == origin))
                        throw new Exception("Missing first browser confirmation. " + (browser.HasExited ? await errors : "Timed out"));
                    var duration = dialog.GetVisualDescendants().OfType<ComboBox>().Single();
                    if (AutomationProperties.GetName(duration) != "Срок доступа")
                        throw new Exception("The browser, not Studio, must display the picker");
                    duration.SelectedIndex = 1;
                    click("Разрешить");
                    await Task.Delay(150);
                    HideStudio();
                    if (window.IsVisible) throw new Exception("Studio did not hide after approval");
                    for (int i = 0; i < 400 && (!window.IsVisible || active() == window) && !browser.HasExited; i++)
                        await Task.Delay(50);
                    if (!window.IsVisible || active() == window ||
                        !active().GetVisualDescendants().OfType<TextBlock>().Any(label => label.Text == origin) ||
                        !active().GetVisualDescendants().OfType<Button>().Any(b => Equals(b.Content, "Обновить пароль")))
                        throw new Exception("Missing password update from tray. " + (browser.HasExited ? await errors : "Timed out"));
                    click("Отклонить");
                    await browser.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(15));
                    if (browser.ExitCode != 0 || active() != window) throw new Exception("Browser session fill failed. " + await errors);
                    Console.WriteLine($"PASS: {(edge ? "Edge" : "Chromium")} field icon, approval, default account, tray autofill and update prompt");
                }
                finally { if (!browser.HasExited) browser.Kill(entireProcessTree: true); }
            }
        }
        Process Start()
        {
            var start = new ProcessStartInfo(Environment.ProcessPath!)
            {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardInput = true
            };
            if (Path.GetFileNameWithoutExtension(Environment.ProcessPath) == "dotnet")
                start.ArgumentList.Add(typeof(BrowserTests).Assembly.Location);
            start.ArgumentList.Add(BrowserHost.Extension);
            start.ArgumentList.Add("--parent-window=0");
            return Process.Start(start)!;
        }
        async Task<JsonElement> Send(Process client, object message, string site, string action, bool list = false)
        {
            var data = JsonSerializer.SerializeToUtf8Bytes(message);
            var input = client.StandardInput.BaseStream;
            await input.WriteAsync(BitConverter.GetBytes(data.Length));
            await input.WriteAsync(data);
            await input.FlushAsync();
            if (action is not ("" or "auto"))
            {
                for (int i = 0; i < 160 && (!window.IsVisible || active() == window) && !client.HasExited; i++) await Task.Delay(50);
                var dialog = active();
                if (dialog == window || !dialog.Title!.EndsWith("PID " + client.Id) ||
                    !dialog.GetVisualDescendants().OfType<TextBlock>().Any(label => label.Text == site))
                    throw new Exception("Missing browser origin or process in confirmation");
                if (action == "save-missing-login")
                {
                    dialog.GetVisualDescendants().OfType<TextBox>().Single().Text = "tester";
                    click("Далее");
                    for (int i = 0; i < 80 && (active() == window || active() == dialog); i++) await Task.Delay(50);
                    dialog = active();
                    if (dialog == window || !dialog.GetVisualDescendants().OfType<TextBlock>().Any(label => label.Text == site))
                        throw new Exception("Missing second confirmation after entering login");
                }
                if (action.StartsWith("save-"))
                    click(action == "save-deny" ? "Отклонить" : action == "save-new" ? "Сохранить" : "Обновить пароль");
                else
                {
                    var pickers = dialog.GetVisualDescendants().OfType<ComboBox>().ToArray();
                    var duration = pickers.Single(p => AutomationProperties.GetName(p) == "Срок доступа");
                    if (duration.SelectedIndex != 0 || !duration.Items.Cast<string>().SequenceEqual(["Один раз", "До конца сеанса"]))
                        throw new Exception("Invalid browser duration choices or default");
                    var choices = pickers.SingleOrDefault(p => p != duration);
                    if (site == origin && !list)
                    {
                        if (choices?.ItemCount != 2) throw new Exception("Browser account choices");
                        choices.SelectedIndex = 1;
                    }
                    else if (choices != null) throw new Exception("Unexpected project grant picker");
                    if (action is "session" or "edit") duration.SelectedIndex = 1;
                    if (action == "edit") Save("Changed during consent", url, "new", "new");
                    click(action == "deny" ? "Отклонить" : "Разрешить");
                }
            }
            var output = client.StandardOutput.BaseStream;
            var header = new byte[4];
            await output.ReadExactlyAsync(header).AsTask().WaitAsync(TimeSpan.FromSeconds(8));
            var response = new byte[BitConverter.ToInt32(header)];
            await output.ReadExactlyAsync(response).AsTask().WaitAsync(TimeSpan.FromSeconds(8));
            using var doc = JsonDocument.Parse(response);
            if (window.IsVisible && active() != window) throw new Exception("Unexpected interactive browser prompt");
            return doc.RootElement.Clone();
        }
        async Task Query(Process client, string site, string action, string expectedLogin = "", string expectedPassword = "")
        {
            var result = await Send(client, new { origin = site, automatic = action == "auto" }, site, action);
            if (expectedPassword != "" && result.GetProperty("session").GetBoolean() != (action != "once"))
                throw new Exception("Unexpected browser session marker");
            if (expectedPassword == "" ? result.EnumerateObject().Count() != 1 || result.GetProperty("error").GetString() != "denied"
                : result.GetProperty("login").GetString() != expectedLogin || result.GetProperty("password").GetString() != expectedPassword)
                throw new Exception("Unexpected native message");
        }
        using var host = Start();
        using var other = Start();
        try
        {
            const string sample = "пароль\"🔑";
            Task<JsonElement> List(Process client, string mode, string site = origin) =>
                Send(client, new { origin = site, action = "accounts", automatic = mode == "auto" }, site, mode, true);
            Task<JsonElement> Select(Process client, Guid ticket, Guid id, string site = origin, bool automatic = false) =>
                Send(client, new { origin = site, action = "select", ticket, id, automatic }, site, "");
            static void Denied(JsonElement answer)
            {
                if (answer.EnumerateObject().Count() != 1 || answer.GetProperty("error").GetString() != "denied")
                    throw new Exception("Browser selection should have been denied");
            }
            Denied(await List(host, "auto"));
            Denied(await List(host, "deny"));
            var once = await List(host, "once");
            var entries = once.GetProperty("accounts");
            if (once.GetProperty("session").GetBoolean() || entries.GetArrayLength() != 2 ||
                entries[1].GetProperty("login").GetString() != "второй" ||
                entries.EnumerateArray().Any(a => a.EnumerateObject().Any(p => p.Name is not ("login" or "id" or "title"))))
                throw new Exception("Unsafe account list");
            var ticket = once.GetProperty("ticket").GetGuid();
            var id = entries[1].GetProperty("id").GetGuid();
            Denied(await Select(other, ticket, id));
            Denied(await Select(host, ticket, id, origin + ":8443"));
            Denied(await Select(host, ticket, id, automatic: true));
            Denied(await Select(host, Guid.NewGuid(), id));
            var picked = await Select(host, ticket, id);
            if (picked.GetProperty("password").GetString() != sample || picked.GetProperty("session").GetBoolean())
                throw new Exception("Incorrect single-use account choice");
            Denied(await Select(host, ticket, id));
            Denied(await List(host, "auto"));
            var session = await List(host, "session");
            HideStudio();
            async Task<string> Status() => (await Send(host, new { action = "status" }, "", "")).GetProperty("state").GetString();
            if (await Status() != "ready" || window.IsVisible) throw new Exception("Tray status failed");
            Denied(await List(other, "auto"));
            var hidden = await List(host, "auto");
            var filled = await Select(host, hidden.GetProperty("ticket").GetGuid(), id, automatic: true);
            if (filled.GetProperty("password").GetString() != sample || window.IsVisible)
                throw new Exception("Approved background fill in tray");
            Denied(await List(other, "deny"));
            if (!window.IsVisible) throw new Exception("Manual confirmation did not restore Studio");
            Console.WriteLine("PASS: tray background fill, session isolation and manual restore");
            var current = await List(host, "auto");
            Denied(await Select(host, session.GetProperty("ticket").GetGuid(), id));
            Denied(await Select(host, current.GetProperty("ticket").GetGuid(), Guid.NewGuid(), automatic: true));
            var only = await List(host, "once", origin + ":8443");
            if (only.GetProperty("siteKey").GetString() == session.GetProperty("siteKey").GetString() ||
                only.GetProperty("accounts").GetArrayLength() != 1) throw new Exception("Browser site scope");
            var onlyId = only.GetProperty("accounts")[0].GetProperty("id").GetGuid();
            var single = await Select(host, only.GetProperty("ticket").GetGuid(), onlyId, origin + ":8443");
            if (single.GetProperty("password").GetString() != "two") throw new Exception("Single account selection");
            current = await List(host, "auto");
            manager.ClearBrowserGrants();
            Denied(await Select(host, current.GetProperty("ticket").GetGuid(), id, automatic: true));
            Console.WriteLine("PASS: browser metadata, one-time tickets, replay, revocation, account and origin isolation");
            await Query(host, origin + ".fake.test", "");
            await Query(host, origin, "auto");
            await Query(host, origin, "deny");
            await Query(host, origin, "once", "второй", sample);
            await Query(host, origin, "auto");
            await Query(host, origin, "session", "второй", sample);
            await Query(host, origin, "auto", "второй", sample);
            await Query(host, origin, "", "второй", sample);
            await Query(other, origin, "auto");
            await Query(other, origin, "deny");
            await Query(host, origin + ":8443", "auto");
            await Query(host, origin + ":8443", "once", "", "two");
            await Query(host, origin, "", "второй", sample);
            ToggleSwitch Passwords() => window.GetVisualDescendants().OfType<ToggleSwitch>().Single(t =>
                AutomationProperties.GetName(t) == "Пароли и токены");
            Passwords().IsChecked = false;
            await Query(host, origin, "auto");
            await Query(host, origin, "");
            Passwords().IsChecked = true;
            await Task.Delay(150);
            active().GetVisualDescendants().OfType<TextBox>().Single().Text = "012345";
            click("Включить");
            await Task.Delay(150);
            await Query(host, origin, "session", "второй", sample);
            manager.ClearBrowserGrants();
            await Query(host, origin, "auto");
            await Query(host, origin, "session", "второй", sample);
            manager.Lock();
            await Query(host, origin, "auto");
            manager.Unlock(master);
            await Query(host, origin, "auto");
            await Query(host, origin, "session", "второй", sample);
            var account = manager.BrowserAccounts(origin).Single(a => a.Login == "второй");
            var beforeEdit = await List(host, "session");
            manager.SaveEntry(new ProjectSecret(account.Title, "changed")
                { Details = manager.Details(account.Title.Id) }, []);
            Denied(await Select(host, beforeEdit.GetProperty("ticket").GetGuid(), id));
            Denied(await List(host, "auto"));
            await Query(host, origin, "auto");
            await Query(host, origin, "session", "второй", "changed");
            manager.SetUsePinForSecrets(true);
            await Query(host, origin, "", "второй", "changed");
            manager.LockScreen();
            await Query(host, origin, "auto");
            if (!manager.Resume("012345")) throw new Exception("Browser test could not resume");
            await Query(host, origin, "edit");
            manager.Lock();
            manager.Unlock(master);
            manager.SetUsePinForSecrets(false);
            HideStudio();
            manager.Lock();
            Denied(await List(host, "auto"));
            if (await Status() != "locked" || window.IsVisible || manager.IsOpen) throw new Exception("Tray unlock");
            manager.Unlock(master);
            const string signup = "https://signup.example.test";
            Task<JsonElement> Write(string password, string mode) => Send(host,
                new { origin = signup, action = "save", entry = new { login = mode == "save-missing-login" ? "" : "tester", password } }, signup, mode);
            Denied(await Write(sample, "save-deny"));
            if (manager.BrowserAccounts(signup).Length != 0) throw new Exception("Unapproved write");
            if ((await Write(sample, "save-new")).GetProperty("state").GetString() != "saved")
                throw new Exception("Save failed");
            var created = manager.BrowserAccounts(signup).Single().Title.Id;
            Denied(await Write("next", "save-deny"));
            if (manager.ReadValue(created) != sample ||
                (await Write("next", "save-missing-login")).GetProperty("state").GetString() != "updated" ||
                (await Write("next", "save-update")).GetProperty("state").GetString() != "unchanged" ||
                manager.ReadValue(created) != "next" || manager.History(created).Length != 1)
                throw new Exception("Browser password update or history");
            tray.IsChecked = false;
            Console.WriteLine("PASS: locked tray, save, decline, update, unchanged password and history");
            foreach (var client in new[] { host, other })
            {
                client.StandardInput.Close();
                await client.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(8));
                if (client.ExitCode != 0) throw new Exception("Browser host failed");
            }
        }
        finally
        {
            if (!host.HasExited) host.Kill();
            if (!other.HasExited) other.Kill();
        }
        Console.WriteLine("PASS: browser approval, exact origin, session reuse, new process, edits, revocation and locks");
    }
}
#endif
