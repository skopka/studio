using System.Diagnostics;
#if WINDOWS
using System.IO.Pipes;
#endif
using System.Text;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using Skopka.Studio;

internal static class LocalApiTests
{
    private static async Task CheckListenerRecovery()
    {
#if WINDOWS
        // Connect and close before the first wait, without racing the listener task.
        var name = $"Studio.test.{Guid.NewGuid():N}";
        using (var pipe = new NamedPipeServerStream(name, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
                   PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly))
        {
            using (var early = new NamedPipeClientStream(".", name)) await early.ConnectAsync(2000);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(4));
            var listening = LocalApiServer.WaitForClient(pipe, timeout.Token);
            using var next = new NamedPipeClientStream(".", name);
            await next.ConnectAsync(timeout.Token);
            await listening;
            pipe.Disconnect();
        }
#endif
        int requests = 0;
        using var server = new LocalApiServer((peer, query, token) =>
        {
            requests++;
            return Task.FromResult<byte[]>(null);
        });
        var start = new ProcessStartInfo(OperatingSystem.IsWindows() ? "python" : "python3")
        {
            WorkingDirectory = AppContext.BaseDirectory, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardError = true, RedirectStandardOutput = true
        };
        start.ArgumentList.Add("-B");
        start.ArgumentList.Add("-c");
        start.ArgumentList.Add($$"""
            import os, struct, time
            from skopka_studio import Studio, _windows, _unix
            pid = {{Environment.ProcessId}}
            client = Studio(pid)
            connect = _windows if os.name == 'nt' else _unix

            def check(stage):
                try:
                    client.token(project='Fixture', name='Probe')
                except PermissionError as ex:
                    if str(ex) == 'Denied, busy or value unavailable':
                        return
                    raise
                except Exception as ex:
                    raise RuntimeError(stage) from ex
                raise RuntimeError('Expected test denial')

            check('baseline')
            if os.name == 'nt':
                time.sleep(0.25)
                os.path.exists(rf'\\.\pipe\Skopka.Studio.password.v1.{pid}')
                check('after os.path.exists')
                with connect(pid):
                    pass
                check('after immediate close')
            for payload in (b'', b'x', struct.pack('<i', 20) + b'{'):
                with connect(pid) as stream:
                    stream.write(payload)
                    stream.flush()
                    time.sleep(0.1)
                check('after EOF at byte ' + str(len(payload)))
            with connect(pid) as stream:
                stream.write(b'x')
                stream.flush()
                time.sleep(5.5)
                check('while stalled client still holds its handle')
            check('after timeout')
            """);
        using var client = Process.Start(start)!;
        try
        {
            await client.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(25));
            if (client.ExitCode != 0) throw new Exception(await client.StandardError.ReadToEndAsync());
            if (requests != (OperatingSystem.IsWindows() ? 8 : 6)) throw new Exception("Unexpected API dispatch count");
        }
        finally { if (!client.HasExited) client.Kill(); }
        Console.WriteLine("PASS: listener survives empty connection, partial frames, read timeout and reconnect");
    }

    private static async Task CheckRestart(IClassicDesktopStyleApplicationLifetime desktop, string directory)
    {
        const string master = "disposable test master";
        const string startup = "Предлагать разблокировать хранилище при запуске";
        const string prompt = "Предлагать разблокировку при возвращении";
        const string pin = "Использовать PIN для разблокировки";
        const string api = "Локальный API";
        var vault = Path.Combine(directory, "vault.bin");
        Directory.CreateDirectory(directory);
        Window Active() => desktop.Windows.Last(w => w.IsVisible);
        void Click(string name) => Active().GetVisualDescendants().OfType<Button>().Single(b =>
            AutomationProperties.GetName(b) == name || Equals(b.Content, name)).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        ToggleSwitch Toggle(string name) => Active().GetVisualDescendants().OfType<ToggleSwitch>().Single(t =>
            AutomationProperties.GetName(t) == name);
        async Task<StudioWindow> Open(SecretManager manager)
        {
            var window = new StudioWindow(manager, directory) { ShowInTaskbar = false };
            window.Show();
            Click("Настройки");
            await Task.Delay(150);
            return window;
        }
        async Task Enable(string name)
        {
            Toggle(name).IsChecked = true;
            await Task.Delay(120);
            Active().GetVisualDescendants().OfType<TextBox>().Single().Text = "012345";
            Click("Включить");
            await Task.Delay(120);
            if (Toggle(name).IsChecked != true) throw new Exception("Could not enable " + name);
        }
        using (var first = new SecretManager(vault))
        {
            first.Create(master);
            first.EnablePin("012345");
            first.SetUsePinForSecrets(true);
            first.SaveProject(new StudioProject(Guid.Empty, "Work"));
            first.AddSecret("Work", "Token", "sample");
            var window = await Open(first);
            // This scenario needs a locked vault until the first permitted API request.
            Toggle(startup).IsChecked = false;
            var timer = window.GetVisualDescendants().OfType<Button>().Single(b => Equals(b.Content, "15 мин"));
            ((MenuFlyout)timer.Flyout).Items.Cast<MenuItem>().Single(m => Equals(m.Header, "4 часа"))
                .RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            Toggle(prompt).IsChecked = true;
            await Enable(api);
            Toggle("Публичные ключи").IsChecked = false;
            await Task.Delay(120);
            await Enable("Приватные ключи");
            window.Close();
        }
        var start = new ProcessStartInfo(OperatingSystem.IsWindows() ? "python" : "python3")
        {
            WorkingDirectory = AppContext.BaseDirectory, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardError = true, RedirectStandardOutput = true, RedirectStandardInput = true
        };
        start.ArgumentList.Add("-B");
        start.ArgumentList.Add("-c");
        start.ArgumentList.Add($$"""
            from skopka_studio import Studio
            api = Studio({{Environment.ProcessId}})
            for i in range(2):
                input()
                try:
                    api.public_key(project="Work", name="Token")
                    raise RuntimeError("disabled category accepted")
                except PermissionError:
                    pass
                print("denied", flush=True)
                input()
                assert api.token(project="Work", name="Token") == "sample"
                print("ok", flush=True)
            """);
        using var client = Process.Start(start)!;
        try
        {
            for (int round = 0; round < 2; round++)
            {
                using var manager = new SecretManager(vault);
                var window = await Open(manager);
                if (Active() != window || manager.IsOpen || manager.CanResumeVault || Toggle(pin).IsChecked != true ||
                    Toggle(startup).IsChecked != false || Toggle(prompt).IsChecked != true || Toggle(api).IsChecked != true ||
                    Toggle("Приватные ключи").IsChecked != true || Toggle("Публичные ключи").IsChecked != false ||
                    !window.GetVisualDescendants().OfType<Button>().Any(b => Equals(b.Content, "4 часа")))
                    throw new Exception("Security settings not restored before unlock");
                await client.StandardInput.WriteLineAsync("start");
                if (await client.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(8)) != "denied" ||
                    Active() != window || manager.IsOpen) throw new Exception("Disabled category asked to unlock");
                await client.StandardInput.WriteLineAsync("request");
                for (int i = 0; i < 160 && Active() == window && !client.HasExited; i++) await Task.Delay(40);
                if (Active() == window || !Active().Title.EndsWith("PID " + client.Id) || manager.IsOpen)
                    throw new Exception("Missing master password request");
                Active().GetVisualDescendants().OfType<TextBox>().Single().Text = master;
                Click("Открыть");
                for (int i = 0; i < 160 && !Active().GetVisualDescendants().OfType<Button>().Any(b =>
                    Equals(b.Content, "Разрешить")); i++) await Task.Delay(40);
                if (!manager.IsOpen || !manager.UsePinForSecrets || Active() == window)
                    throw new Exception("Missing fresh process consent after restart");
                Click("Разрешить");
                if (await client.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(8)) != "ok")
                    throw new Exception("Token not received");
                await Task.Delay(120);
                if (round == 1) Toggle(api).IsChecked = false;
                window.Close();
            }
            await client.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
            if (client.ExitCode != 0) throw new Exception(await client.StandardError.ReadToEndAsync());
        }
        finally { if (!client.HasExited) client.Kill(); }
        using (var disabled = new SecretManager(vault))
        {
            var window = await Open(disabled);
            if (Toggle(api).IsChecked != false) throw new Exception("Manual API disable not retained");
            window.Close();
        }
        File.WriteAllBytes(Path.Combine(directory, "local-api.bin"), [1, 2, 3]);
        using (var invalid = new SecretManager(vault))
        {
            var window = await Open(invalid);
            if (Toggle(api).IsChecked != false) throw new Exception("Invalid settings enabled API");
            window.Close();
        }
        // A failed write must not start a listener or silently change the displayed timer.
        var blocked = Path.Combine(directory, "blocked");
        Directory.CreateDirectory(Path.Combine(blocked, "local-api.bin"));
        Directory.CreateDirectory(Path.Combine(blocked, "idle-minutes.txt"));
        using (var inaccessible = new SecretManager(Path.Combine(blocked, "vault.bin")))
        {
            var window = new StudioWindow(inaccessible, blocked) { ShowInTaskbar = false };
            window.Show();
            Click("Настройки");
            await Task.Delay(150);
            var timer = window.GetVisualDescendants().OfType<Button>().Single(b => Equals(b.Content, "15 мин"));
            ((MenuFlyout)timer.Flyout).Items.Cast<MenuItem>().Single(m => Equals(m.Header, "4 часа"))
                .RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            if (!Equals(timer.Content, "15 мин")) throw new Exception("Timer changed without persistence");
            Toggle(api).IsChecked = true;
            await Task.Delay(150);
            if (Toggle(api).IsChecked != false || !window.GetVisualDescendants().OfType<TextBlock>().Any(t =>
                t.Text?.Contains("Не удалось сохранить настройки API") == true))
                throw new Exception("API started or missing error on settings write failure");
            window.Close();
        }
        Console.WriteLine("PASS: security settings, API at launch, disabled categories, master before consent, same client reauthorization and opt-out");
    }

    internal static async Task Check(IClassicDesktopStyleApplicationLifetime desktop, StudioWindow window, SecretManager manager, string directory)
    {
        void Check(bool success, string step)
        {
            if (!success) throw new Exception(step);
        }
        if (desktop.Args.Contains("--local-api"))
        {
            await CheckListenerRecovery();
            await CheckRestart(desktop, Path.Combine(directory, "restart"));
        }
        var grants = new ApiGrants();
        var key = new ApiGrant(new(1, 2, "pwsh"), Guid.NewGuid(), Guid.NewGuid());
        var categories = Enum.GetValues<ApiPermission>();
        foreach (var duration in new[] { ApiDuration.Once, (ApiDuration)999 })
        {
            grants.Allow(key, categories, duration, 0);
            Check(!grants.Allows(key, ApiPermission.Passwords, 0), "Cannot cache one-time or unknown duration");
        }
        foreach (var (duration, minutes) in new[] { (ApiDuration.Minutes15, 15), (ApiDuration.Hour, 60),
            (ApiDuration.Hours2, 120), (ApiDuration.Hours4, 240), (ApiDuration.Hours8, 480) })
        {
            const long start = 10_000_000_000;
            grants.Allow(key, categories, duration, start);
            var end = start + minutes * 60_000L;
            Check(grants.Allows(key, ApiPermission.Sops, end - 1) &&
                !grants.Allows(key, ApiPermission.Sops, end), "Absolute expiry " + duration);
        }
        grants.Allow(key, categories, ApiDuration.Session, 0);
        foreach (var category in categories)
            Check(grants.Allows(key, category, 30L * 24 * 60 * 60 * 1000) == (category != ApiPermission.PrivateKeys),
                "Session scope " + category);
        Console.WriteLine("PASS: one-time requests, all five absolute deadlines and session lifetime");
        foreach (var other in new[] { key with { Peer = key.Peer with { Started = 3 } },
            key with { Peer = key.Peer with { Pid = 4 } }, key with { Peer = key.Peer with { Image = "other" } },
            key with { Vault = Guid.NewGuid() }, key with { Project = Guid.NewGuid() } })
            Check(!grants.Allows(other, ApiPermission.Passwords, 1), "Process, vault and project isolation");
        var loose = key with { Project = Guid.Empty, UnassignedEntry = Guid.NewGuid() };
        grants.Allow(loose, [ApiPermission.Passwords], ApiDuration.Hour, 0);
        Check(grants.Allows(loose, ApiPermission.Passwords, 1) &&
            !grants.Allows(loose with { UnassignedEntry = Guid.NewGuid() }, ApiPermission.Passwords, 1), "Unassigned entry isolation");
        grants.Revoke(ApiPermission.Sops);
        Check(!grants.Allows(key, ApiPermission.Sops, 1) && grants.Allows(key, ApiPermission.Passwords, 1), "Category revocation");
        grants.Clear();
        Check(!grants.Allows(key, ApiPermission.Passwords, 1), "Revocation");
        Console.WriteLine("PASS: process, vault, project, category and unassigned entry scopes");

        const string master = "disposable test password";
        manager.Create(master);
        var project = manager.SaveProject(new StudioProject(Guid.Empty, "Work"));
        var folder = manager.SaveFolder(project.Id, null, "Private");
        SecretTitle Add(string name, Guid? location = null) =>
            manager.SaveEntry(new ProjectSecret(new SecretTitle(Guid.Empty, project.Name, name, SecretKind.Login), "абв-1234")
                { Details = new SecretDetails { Login = "sample" } }, [], folderId: location);
        var title = Add("Login");
        Add("Duplicate");
        Add("Duplicate", folder.Id);
        var token = manager.AddSecret("Work", "Token", "sample");
        var age = await SecretGenerator.Age();
        var ssh = SecretGenerator.Ssh("Ed25519");
        var identity = manager.SaveEntry(new ProjectSecret(new SecretTitle(Guid.Empty, "Work", "Age", SecretKind.Age),
            age.Private) { Details = new SecretDetails { PublicKey = age.Public } }, []);
        var sshTitle = manager.SaveEntry(new ProjectSecret(new SecretTitle(Guid.Empty, "Work", "SSH", SecretKind.Ssh),
            ssh.Private) { Details = new SecretDetails { PublicKey = ssh.Public } }, []);
        Check(await manager.ApiPublicKey(identity, "") == age.Public && await manager.ApiPublicKey(sshTitle, "") == ssh.Public &&
            await manager.ApiPublicKey(identity, age.Private) == null && await manager.ApiPublicKey(sshTitle, ssh.Private) == null,
            "Legacy key derivation and public field isolation");
        manager.SelectProject(project.Id);
        var file = Path.Combine(directory, "config.json");
        var config = new Configuration("""{"db":{"password":"test-value","user":"demo"},"items":[42],"open":"clear","stacks/shared/kubernetes/kubeconfig.test.local":"fixture-config"}""");
        var ciphertext = await manager.ProtectConfiguration(config, identity.Id, ["$.open"]);
        await File.WriteAllTextAsync(file, ciphertext);
        manager.ConfigureFile(file, project.Id, "JSON", identity.Id, displayName: "Database");
        var otherFile = Path.Combine(directory, "other.json");
        manager.ConfigureFile(otherFile, project.Id, "JSON", Guid.Empty, displayName: "Unbound");
        foreach (var (syntax, source, field) in new[] {
            ("YAML", "db:\n  token: hello\n", "db.token"), (".env", "TOKEN=hello\n", "TOKEN"), ("INI", "[db]\ntoken=hello\n", "db.token") })
        {
            var saved = Path.Combine(directory, "fixture-" + syntax);
            var text = await manager.ProtectConfiguration(new Configuration(source, syntax: syntax), identity.Id, []);
            await File.WriteAllTextAsync(saved, text);
            manager.ConfigureFile(saved, project.Id, syntax, identity.Id);
            var value = await ApiSopsValue.Load(manager.Attachment(saved)!, field, default);
            Check(value != null && await manager.ApiExtract(value, identity.Id) == "hello", "SOPS " + syntax);
        }
        Console.WriteLine("PASS: public key derivation and SOPS extraction for YAML, .env and INI");
        manager.SelectProject(Guid.Empty);
        var request = new PasswordRequest(Guid.NewGuid(), null, "work", "login", false);
        Check(manager.PasswordMatches(request).Single().Id == title.Id &&
            manager.PasswordMatches(request with { Name = "Duplicate" }).Length == 2 &&
            manager.PasswordMatches(request with { Name = "Log" }).Length == 0 &&
            manager.PasswordMatches(new(request.Session, token.Id, null, null, false)).Length == 0, "Exact lookup");
        Console.WriteLine("PASS: project lookup independent of selection, ambiguous names and non-login rejection");

        PasswordRequest Query(ApiTarget target) => new(request.Session, null, null, null, false, target);
        var privateQuery = Query(new("privateKey", identity.Id));
        Check(!Query(new("anything", identity.Id)).Valid && !Query(new("sops", identity.Id)).Valid &&
            !Query(new("token", token.Id, Path: "db.password")).Valid &&
            !(privateQuery with { Credential = true }).Valid && !(privateQuery with { Id = token.Id }).Valid &&
            manager.PasswordMatches(privateQuery).Single() == manager.AllTitles.Single(t => t.Id == identity.Id) &&
            manager.PasswordMatches(Query(new("token", identity.Id))).Length == 0 &&
            manager.PasswordMatches(Query(new("publicKey", token.Id))).Length == 0, "Request type isolation");
        var otherProject = manager.SaveProject(new StudioProject(Guid.Empty, "Other") { Entries = [token.Id, identity.Id] });
        var otherConfig = Path.Combine(directory, "second.json");
        await File.WriteAllTextAsync(otherConfig, ciphertext);
        manager.SelectProject(otherProject.Id);
        manager.ConfigureFile(otherConfig, otherProject.Id, "JSON", identity.Id, displayName: "Second");
        var otherFileId = manager.Attachment(otherConfig)!.Id;
        manager.SelectProject(Guid.Empty);
        var link = manager.Attachment(file)!;
        var byId = new ApiTarget("sops", link.Id, Path: "db.password");
        Check(Query(byId).Valid && manager.ApiFiles(byId).Single() == link &&
            !Query(byId with { Id = Guid.Empty }).Valid && !Query(byId with { Path = null }).Valid &&
            !Query(byId with { Project = "Work" }).Valid && !Query(byId with { File = "Database" }).Valid &&
            !Query(byId with { Name = "Database" }).Valid, "Exclusive file ID or project/file selector");
        var oldId = manager.Attachment(otherFile)!.Id;
        manager.ConfigureFile(otherFile, project.Id, "JSON", Guid.Empty, displayName: "Database");
        Check(manager.ApiFiles(new("sops", Project: "Work", File: "Database")).Length == 2 &&
            manager.ApiFiles(byId with { Id = oldId }).Single().Path == otherFile, "Ambiguous label resolved by ID");
        manager.ConfigureFile(otherFile, Guid.Empty, null, Guid.Empty);
        manager.ConfigureFile(otherFile, project.Id, "JSON", Guid.Empty, displayName: "Unbound");
        Check(manager.ApiFiles(byId with { Id = oldId }).Length == 0, "Stale file ID after reattachment");
        Check(manager.ApiFileKey(link)?.Id == identity.Id && manager.ApiFileKey(manager.Attachment(otherFile)!) == null,
            "Attached age key required");
        Check(manager.ApiFiles(new("sops", Project: "Other", File: "Database")).Length == 0 &&
            manager.ApiFiles(new("sops", Project: "Work", File: file)).Length == 0, "File scope");
        Console.WriteLine("PASS: typed selectors, no private grants, only project attachments with a bound key");

        Window Active() => desktop.Windows.Last(w => w.IsVisible);
        void Click(string text)
        {
            var button = Active().GetVisualDescendants().OfType<Button>().Single(b =>
                AutomationProperties.GetName(b) == text || Equals(b.Content, text));
            button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        }
        ToggleSwitch Toggle(string name = "Локальный API") => window.GetVisualDescendants().OfType<ToggleSwitch>().Single(t =>
            AutomationProperties.GetName(t) == name);
        Click("Настройки");
        await Task.Delay(150);
        var idle = window.GetVisualDescendants().OfType<Button>().Single(b => Equals(b.Content, "15 мин"));
        var options = ((MenuFlyout)idle.Flyout).Items.Cast<MenuItem>().Select(m => m.Header).ToArray();
        Check(options.Contains("1 час") && options.Contains("4 часа"), "Idle timer options");
        Check(Toggle().IsChecked == false, "Opt-in");
        async Task Enable()
        {
            Toggle().IsChecked = true;
            await Task.Delay(140);
            Check(Active() != window && Toggle().IsChecked == false, "PIN required before activation");
            Active().GetVisualDescendants().OfType<TextBox>().Single().Text = "012345";
            Click("Включить");
            await Task.Delay(150);
            Check(Active() == window && Toggle().IsChecked == true, "Local API not enabled");
        }
        manager.Lock();
        Toggle().IsChecked = true;
        await Task.Delay(150);
        var pin = Active().GetVisualDescendants().OfType<TextBox>().Single();
        var settingsDialog = Active();
        var actions = settingsDialog.GetVisualDescendants().OfType<Button>().Where(b => b.IsEffectivelyVisible).ToArray();
        Check(settingsDialog.Owner == window && pin.IsFocused && pin.PasswordChar != default && pin.Opacity == 0 &&
            actions.Length == 2 && actions.Any(b => b.IsDefault && Equals(b.Content, "Включить")) &&
            actions.Any(b => b.IsCancel) && actions.All(b => b.Flyout == null), "PIN focus, mask and settings-only actions");
        var dots = settingsDialog.GetVisualDescendants().OfType<TextBlock>().Single(t => t.Text == "_");
        pin.Text = "012";
        await Task.Delay(100);
        Check(dots.Text == "●●●" && Toggle().IsChecked == false, "Missing masked PIN feedback");
        Click("Включить");
        await Task.Delay(100);
        Check(dots.Text == "_" && settingsDialog.GetVisualDescendants().OfType<TextBlock>().Any(t =>
            t.Text == "Введите PIN от 4 до 8 цифр."), "Short PIN accepted or missing validation");
        pin.Text = "999999";
        Click("Включить");
        await Task.Delay(100);
        Check(Active() == settingsDialog && Toggle().IsChecked == false && string.IsNullOrEmpty(pin.Text) && pin.IsFocused &&
            dots.Text == "_" && settingsDialog.GetVisualDescendants().OfType<TextBlock>().Any(t =>
                t.Text == "Неверный текущий PIN."), "Wrong PIN accepted or missing error");
        Click("Отмена");
        await Task.Delay(100);
        Check(Active() == window && Toggle().IsChecked == false, "Cancel enabled API");
        await Enable();
        Check(!manager.IsOpen, "Settings PIN unlocked vault");
        Check(Toggle("Пароли и токены").IsChecked == true && Toggle("Приватные ключи").IsChecked == false &&
            Toggle("Публичные ключи").IsChecked == true && Toggle("Значения из файлов SOPS").IsChecked == true, "Permission defaults");
        manager.Unlock(master);
        Console.WriteLine("PASS: PIN before API activation, wrong PIN, cancellation, separate vault lock");
        Console.WriteLine("PASS: opt-in and one/four hour idle settings");
#if WINDOWS
        if (desktop.Args.Contains("--local-api")) await BrowserTests.Check(manager, Active, Click, master);
        if (desktop.Args.Contains("--browser-only")) return;
#endif

        string exe = desktop.Args.Contains("--ps51") ? "powershell.exe" : "pwsh.exe";
        string setup = """
            $ErrorActionPreference = 'Stop'
            $m = Import-Module .\Skopka.Studio.psm1 -PassThru
            & $m { $script:StudioExe = Join-Path (Get-Location) 'Skopka.Smoke.exe' }
            """ + "\n";
        Process Run(string body)
        {
            var start = new ProcessStartInfo(exe) { WorkingDirectory = AppContext.BaseDirectory, UseShellExecute = false,
                CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = true };
            start.ArgumentList.Add("-NoProfile");
            start.ArgumentList.Add("-NonInteractive");
            start.ArgumentList.Add("-EncodedCommand");
            start.ArgumentList.Add(Convert.ToBase64String(Encoding.Unicode.GetBytes(setup + body)));
            return Process.Start(start)!;
        }
        async Task Wait(Process shell, Func<bool> ready)
        {
            for (int i = 0; i < 300 && !ready() && !shell.HasExited; i++) await Task.Delay(50);
            if (!ready()) throw new Exception("Local API step failed: " +
                (shell.HasExited ? await shell.StandardError.ReadToEndAsync() : Active().Title));
        }
        async Task Prompt(Process shell, string action)
        {
            await Wait(shell, () => Active() != window && Active().Title.EndsWith("PID " + shell.Id));
            if (action == "Разрешить один раз")
                Check(!Active().GetVisualDescendants().OfType<ComboBox>().Any(), "Private key must not offer durations");
            Click(action);
            await Task.Delay(100);
        }
        async Task Next(Process shell)
        {
            var read = shell.StandardOutput.ReadLineAsync();
            await Wait(shell, () => read.IsCompleted);
            if (await read != "next") throw new Exception("API client did not complete: " +
                (shell.HasExited ? await shell.StandardError.ReadToEndAsync() : Active().Title));
        }
        if (desktop.Args.Contains("--local-api"))
        {
            var start = new ProcessStartInfo(OperatingSystem.IsWindows() ? "python" : "python3")
            {
                WorkingDirectory = AppContext.BaseDirectory, UseShellExecute = false, CreateNoWindow = true,
                RedirectStandardError = true, RedirectStandardOutput = true, RedirectStandardInput = true
            };
            start.ArgumentList.Add("-B");
            start.ArgumentList.Add("-c");
            start.ArgumentList.Add($$"""
                from skopka_studio import Studio
                api = Studio({{Environment.ProcessId}})
                try:
                    api.password(project="Work", name="Duplicate")
                    raise RuntimeError("ambiguous request accepted")
                except LookupError:
                    pass
                assert api.sops_secret(file_id="{{link.Id}}", path="db.password") == "test-value"
                p = api.password(project="Work", name="Login")
                assert p == "абв-1234"
                assert api.password(entry_id="{{title.Id}}") == p
                assert api.credential(entry_id="{{title.Id}}") == ("sample", p)
                import os
                from skopka_studio import _windows, _unix
                with (_windows if os.name == 'nt' else _unix)({{Environment.ProcessId}}):
                    pass
                assert Studio({{Environment.ProcessId}}).password(entry_id="{{title.Id}}") == p
                def denied(f, *args, **kwargs):
                    try:
                        f(*args, **kwargs)
                    except PermissionError:
                        return
                    raise RuntimeError("unexpected data access")
                denied(api.private_key, entry_id="{{identity.Id}}")
                denied(api.token, entry_id="{{title.Id}}")
                denied(api.public_key, entry_id="{{token.Id}}")
                assert api.token(project="Work", name="Token") == "sample"
                assert api.token(entry_id="{{token.Id}}") == "sample"
                assert api.public_key(entry_id="{{identity.Id}}").startswith("age1")
                assert api.public_key(project="Work", name="SSH").startswith("ssh-ed25519 ")
                for path in ["db", "open", "sops.mac", "db.missing", "db.*"]:
                    denied(api.sops_secret, "Work", "Database", path)
                denied(api.sops_secret, "Work", "Unbound", "db.password")
                denied(api.sops_secret, file_id="{{oldId}}", path="db.password")
                denied(api.sops_secret, file_id="{{identity.Id}}", path="db.password")
                denied(api.sops_secret, file_id="{{link.Id}}", path="db")
                try:
                    api.sops_secret("Work", "Database", "db.password", file_id="{{link.Id}}")
                    raise RuntimeError("combined file selectors accepted")
                except ValueError:
                    pass
                assert api.sops_secret(file_id="{{link.Id}}", path="db.password") == "test-value"
                assert api.sops_secret("Work", "Database", "db.password") == "test-value"
                assert api.sops_secret("Work", "config.json", "$.db.password") == "test-value"
                assert api.sops_secret("Work", "Database", "items[0]") == "42"
                assert api.sops_secret(file_id="{{link.Id}}", path='$["stacks/shared/kubernetes/kubeconfig.test.local"]') == "fixture-config"
                denied(api.sops_secret, file_id="{{link.Id}}", path="stacks/shared/kubernetes/kubeconfig.test.local")
                assert api.sops_secret("Work", "fixture-YAML", "db.token") == "hello"
                denied(api.token, project="Other", name="Token")
                denied(api.sops_secret, file_id="{{otherFileId}}", path="db.password")
                assert api.token(project="Other", name="Token") == "sample"
                assert api.sops_secret(file_id="{{otherFileId}}", path="db.password") == "test-value"
                print("next", flush=True)
                input()
                denied(api.token, entry_id="{{token.Id}}")
                assert api.sops_secret(file_id="{{link.Id}}", path="db.password") == "test-value"
                assert api.private_key(entry_id="{{identity.Id}}").startswith("AGE-SECRET-KEY-")
                denied(api.private_key, entry_id="{{identity.Id}}")
                assert api.private_key(entry_id="{{sshTitle.Id}}").startswith("-----BEGIN ")
                print("next", flush=True)
                input()
                assert api.token(entry_id="{{token.Id}}") == "sample"
                """);
            using var client = Process.Start(start)!;
            try
            {
                await Wait(client, () => Active() != window && Active().Title.EndsWith("PID " + client.Id));
                Check(Active().GetVisualDescendants().OfType<TextBlock>().Any(t =>
                    t.Text?.Contains("python", StringComparison.OrdinalIgnoreCase) == true), "Missing client image");
                string DialogText() => string.Join("\n", Active().GetVisualDescendants().OfType<TextBlock>().Select(t => t.Text));
                var text = DialogText();
                Check(text.Contains(link.Id.ToString()) && text.Contains("Work") && text.Contains("$.db.password") &&
                    text.Contains("Весь проект") && text.Contains("Пароли и токены") &&
                    text.Contains("Значения из файлов SOPS") && text.Contains("Публичные ключи"),
                    "Approval must show the resolved project, file and categories");
                ComboBox Duration() => Active().GetVisualDescendants().OfType<ComboBox>().Single();
                var picker = Duration();
                Check(picker.SelectedIndex == 3 && picker.Items.Cast<string>().SequenceEqual(
                    ["Один раз", "15 минут", "1 час", "2 часа", "4 часа", "8 часов", "До конца сеанса"]), "Duration choices");
                picker.SelectedIndex = 0;
                Check(DialogText().Contains("Только текущий запрос") && !DialogText().Contains("Весь проект"), "One-time scope");
                Click("Разрешить");
                await Wait(client, () => Active() != window && DialogText().Contains("Пароль · Login"));
                Check(Duration().SelectedIndex == 3, "A new approval should default to two hours");
                Duration().SelectedIndex = 6;
                Check(DialogText().Contains("До завершения процесса") && DialogText().Contains("Весь проект"), "Session scope");
                Click("Разрешить");
                Console.WriteLine("PASS: one-time SOPS approval followed by separate project session consent");
                // Shared token and shared age key do not grant access to another named project.
                await Wait(client, () => Active() != window && Active().Title.EndsWith("PID " + client.Id));
                Check(Active().GetVisualDescendants().OfType<TextBlock>().Any(t =>
                    t.Text?.Contains("Проект · Other") == true && !t.Text.Contains("Проект · Work")), "Wrong grant project");
                Click("Отклонить");
                await Prompt(client, "Отклонить");
                await Prompt(client, "Разрешить");
                await Next(client);
                Toggle("Пароли и токены").IsChecked = false;
                await Task.Delay(100);
                async Task Permit(string category)
                {
                    Toggle(category).IsChecked = true;
                    await Task.Delay(120);
                    Check(Active() != window && Toggle(category).IsChecked != true, "Require PIN for " + category);
                    Active().GetVisualDescendants().OfType<TextBox>().Single().Text = "012345";
                    Click("Включить");
                    await Task.Delay(150);
                    Check(Active() == window && Toggle(category).IsChecked == true, category);
                }
                await Permit("Приватные ключи");
                await File.WriteAllTextAsync(file, ciphertext + "\n");
                await client.StandardInput.WriteLineAsync("continue");
                await Prompt(client, "Разрешить один раз");
                await Prompt(client, "Отклонить");
                await Prompt(client, "Разрешить один раз");
                await Next(client);
                await Permit("Пароли и токены");
                await client.StandardInput.WriteLineAsync("continue");
                await Prompt(client, "Разрешить");
                await Wait(client, () => client.HasExited);
                Check(client.ExitCode == 0, "Python session failed");
                Console.WriteLine("PASS: one approval per process and project, shared entries, SOPS files, private key prompts and revocation");
            }
            finally { if (!client.HasExited) client.Kill(); }
            // Disconnect while Studio is waiting for consent. No orphan dialog or grant.
            start.ArgumentList[2] = $$"""
                from skopka_studio import Studio
                Studio({{Environment.ProcessId}}).password(entry_id="{{title.Id}}")
                """;
            using (var abandoned = Process.Start(start)!)
            {
                try { await Wait(abandoned, () => Active() != window && Active().Title.EndsWith("PID " + abandoned.Id)); }
                finally { if (!abandoned.HasExited) abandoned.Kill(); }
                for (int i = 0; i < 60 && Active() != window; i++) await Task.Delay(50);
                Check(Active() == window, "Orphan API consent dialog");
            }
            // Disabling the listener must also interrupt a partial frame.
            start.ArgumentList[2] = $$"""
                import os
                from skopka_studio import _windows, _unix
                connect = _windows if os.name == 'nt' else _unix
                with connect({{Environment.ProcessId}}) as stream:
                    stream.write(b'x')
                    stream.flush()
                    print("next", flush=True)
                    try:
                        if stream.read(1):
                            raise RuntimeError("Unexpected response after disable")
                    except OSError:
                        pass
                """;
            using (var partial = Process.Start(start)!)
            {
                try
                {
                    await Next(partial);
                    Toggle().IsChecked = false;
                    await Wait(partial, () => partial.HasExited);
                    Check(partial.ExitCode == 0, "Partial frame survived disable");
                }
                finally { if (!partial.HasExited) partial.Kill(); }
            }
            await Task.Delay(100);
            Check(Active() == window && Toggle().IsChecked == false, "Disable must be immediate");
            Console.WriteLine("PASS: client disconnect closes consent, API disable interrupts pending read");
            manager.UpdatePin("012345", null);
            Toggle().IsChecked = true;
            await Task.Delay(100);
            Check(Active() == window && Toggle().IsChecked == true && Toggle("Приватные ключи").IsChecked == false,
                "No PIN configured, private access reset");
            Toggle().IsChecked = false;
            Console.WriteLine("PASS: Python client, process image, ambiguous lookup, grant reuse across client sessions, project isolation, no-PIN opt-in");
            return;
        }

        using var ps = Run($$"""
            $p = Get-SkopkaPassword -Project Work -Name Login
            if ($p -isnot [securestring] -or $p.Length -ne 8) { throw 'SecureString' }
            $p.Dispose()
            $p = Get-SkopkaPassword -Id '{{title.Id}}'
            if ($p.Length -ne 8) { throw 'Cached request' }
            $p.Dispose()
            'next'
            $null = [Console]::ReadLine()
            $p = Get-SkopkaPassword -Id '{{title.Id}}'
            if ($p.Length -ne 8) { throw 'Unlock' }
            $p.Dispose()
            $c = Get-SkopkaCredential -Id '{{title.Id}}'
            if ($c.UserName -ne 'sample' -or $c.GetNetworkCredential().Password -cne 'абв-1234') { throw 'Credential' }
            $c.Password.Dispose()
            $t = Get-SkopkaToken -Project Work -Name Token
            if ($t -isnot [securestring] -or $t.Length -ne 6) { throw 'Token' }
            $t.Dispose()
            $pub = Get-SkopkaPublicKey -Id '{{identity.Id}}'
            if ($pub -cne '{{age.Public}}') { throw 'Public key' }
            $valueById = Get-SkopkaSopsSecret -FileId '{{link.Id}}' -Path db.password
            if ($valueById -isnot [securestring] -or $valueById.Length -ne 10) { throw 'SOPS field by ID' }
            $valueById.Dispose()
            $v = Get-SkopkaSopsSecret -Project Work -File Database -Path db.password
            if ($v -isnot [securestring] -or $v.Length -ne 10) { throw 'SOPS field' }
            $v.Dispose()
            $k = Get-SkopkaPrivateKey -Project Work -Name Age
            if ($k -isnot [securestring] -or $k.Length -ne {{age.Private.Length}}) { throw 'Private key' }
            $k.Dispose()
            try { $null = Get-SkopkaPrivateKey -Id '{{identity.Id}}'; exit 7 } catch {}
            'next'
            $null = [Console]::ReadLine()
            try { $null = Get-SkopkaPassword -Id '{{title.Id}}'; exit 7 } catch { exit 0 }
            """);
        try
        {
            await Prompt(ps, "Разрешить");
            await Next(ps);
            using (var other = Run("try { $null = Get-SkopkaPassword -Project Work -Name Login; exit 7 } catch { exit 0 }"))
            {
                await Prompt(other, "Отклонить");
                await Wait(other, () => other.HasExited);
                Check(other.ExitCode == 0, "Deny");
            }
            Toggle("Приватные ключи").IsChecked = true;
            await Task.Delay(150);
            Active().GetVisualDescendants().OfType<TextBox>().Single().Text = "012345";
            Click("Включить");
            await Task.Delay(150);
            window.OnComputerLocked();
            Check(!manager.IsOpen, "Lock");
            await ps.StandardInput.WriteLineAsync("continue");
            await Wait(ps, () => Active() != window && Active().GetVisualDescendants().OfType<TextBox>().Any());
            Active().GetVisualDescendants().OfType<TextBox>().Single().Text = master;
            Click("Открыть");
            await Prompt(ps, "Разрешить один раз");
            await Prompt(ps, "Отклонить");
            await Next(ps);
            Toggle().IsChecked = false;
            await Enable();
            await ps.StandardInput.WriteLineAsync("continue");
            await Prompt(ps, "Отклонить");
            await Wait(ps, () => ps.HasExited);
            Check(ps.ExitCode == 0, "Revoke");
            Console.WriteLine("PASS: " + exe + " live consent, reuse, denial, locked vault, credential and revocation");
        }
        finally { if (!ps.HasExited) ps.Kill(); }
    }
}
