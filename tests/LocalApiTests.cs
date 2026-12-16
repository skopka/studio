using System.Diagnostics;
using System.Text;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using Skopka.Studio;

internal static class LocalApiTests
{
    internal static async Task Check(IClassicDesktopStyleApplicationLifetime desktop, StudioWindow window, SecretManager manager)
    {
        void Check(bool success, string step)
        {
            if (!success) throw new Exception(step);
        }
        var grants = new PasswordGrants();
        var key = new PasswordGrant(new(1, 2, "pwsh"), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), null, false);
        grants.Allow(key, 0);
        Check(grants.Allows(key, PasswordGrants.Lifetime - 1) && !grants.Allows(key, PasswordGrants.Lifetime), "Absolute expiry");
        foreach (var other in new[] { key with { Session = Guid.NewGuid() }, key with { Peer = key.Peer with { Started = 3 } },
            key with { Peer = key.Peer with { Pid = 4 } }, key with { Peer = key.Peer with { Image = "other" } }, key with { Scope = Guid.NewGuid() }, key with { Credential = true },
            key with { Entry = Guid.NewGuid() }, key with { Updated = DateTimeOffset.UtcNow } })
            Check(!grants.Allows(other, 1), "Grant isolation");
        grants.Clear();
        Check(!grants.Allows(key, 1), "Revocation");
        Console.WriteLine("PASS: fixed two-hour grants, process, session, vault, entry, revision and field scopes");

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
        manager.SelectProject(Guid.Empty);
        var request = new PasswordRequest(Guid.NewGuid(), null, "work", "login", false);
        Check(manager.PasswordMatches(request).Single().Id == title.Id &&
            manager.PasswordMatches(request with { Name = "Duplicate" }).Length == 2 &&
            manager.PasswordMatches(request with { Name = "Log" }).Length == 0 &&
            manager.PasswordMatches(new(request.Session, token.Id, null, null, false)).Length == 0, "Exact lookup");
        Console.WriteLine("PASS: project lookup independent of selection, ambiguous names and non-login rejection");

        Window Active() => desktop.Windows.Last(w => w.IsVisible);
        void Click(string text)
        {
            var button = Active().GetVisualDescendants().OfType<Button>().Single(b =>
                AutomationProperties.GetName(b) == text || Equals(b.Content, text));
            button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        }
        ToggleSwitch Toggle() => window.GetVisualDescendants().OfType<ToggleSwitch>().Single(t =>
            AutomationProperties.GetName(t) == "Локальный API");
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
        Check(pin.IsFocused && pin.PasswordChar != default, "PIN focus and mask");
        pin.Text = "999999";
        Click("Включить");
        await Task.Delay(100);
        Check(Active() != window && Toggle().IsChecked == false && string.IsNullOrEmpty(pin.Text), "Wrong PIN accepted");
        Click("Отмена");
        await Task.Delay(100);
        Check(Active() == window && Toggle().IsChecked == false, "Cancel enabled API");
        await Enable();
        Check(!manager.IsOpen, "Settings PIN unlocked vault");
        manager.Unlock(master);
        Console.WriteLine("PASS: PIN before API activation, wrong PIN, cancellation, separate vault lock");
        Console.WriteLine("PASS: opt-in and one/four hour idle settings");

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
                p = api.password(project="Work", name="Login")
                assert p == "абв-1234"
                assert api.password(entry_id="{{title.Id}}") == p
                assert api.credential(entry_id="{{title.Id}}") == ("sample", p)
                try:
                    Studio({{Environment.ProcessId}}).password(entry_id="{{title.Id}}")
                    raise RuntimeError("unexpected grant reuse")
                except PermissionError:
                    pass
                """);
            using var client = Process.Start(start)!;
            try
            {
                await Wait(client, () => Active() != window && Active().Title.EndsWith("PID " + client.Id));
                Check(Active().GetVisualDescendants().OfType<TextBlock>().Any(t =>
                    t.Text?.Contains("python", StringComparison.OrdinalIgnoreCase) == true), "Missing client image");
                Click("Разрешить на 2 часа");
                await Prompt(client, "Разрешить на 2 часа");
                await Prompt(client, "Отклонить");
                await Wait(client, () => client.HasExited);
                Check(client.ExitCode == 0, "Python session failed");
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
            Check(Active() == window && Toggle().IsChecked == true, "No PIN configured");
            Toggle().IsChecked = false;
            Console.WriteLine("PASS: Python client, process image, ambiguous lookup, grant reuse, field/session isolation, no-PIN opt-in");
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
            'next'
            $null = [Console]::ReadLine()
            try { $null = Get-SkopkaPassword -Id '{{title.Id}}'; exit 7 } catch { exit 0 }
            """);
        try
        {
            await Prompt(ps, "Разрешить на 2 часа");
            await Next(ps);
            using (var other = Run("try { $null = Get-SkopkaPassword -Project Work -Name Login; exit 7 } catch { exit 0 }"))
            {
                await Prompt(other, "Отклонить");
                await Wait(other, () => other.HasExited);
                Check(other.ExitCode == 0, "Deny");
            }
            window.OnComputerLocked();
            Check(!manager.IsOpen, "Lock");
            await ps.StandardInput.WriteLineAsync("continue");
            await Wait(ps, () => Active() != window && Active().GetVisualDescendants().OfType<TextBox>().Any());
            Active().GetVisualDescendants().OfType<TextBox>().Single().Text = master;
            Click("Открыть");
            await Prompt(ps, "Разрешить на 2 часа");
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
