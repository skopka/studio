#if WINDOWS
using System.Diagnostics;
using System.Text;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using Skopka.Studio;

internal static class PowerShellTests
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
            key with { Peer = key.Peer with { Pid = 4 } }, key with { Scope = Guid.NewGuid() }, key with { Credential = true },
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
            AutomationProperties.GetName(t) == "Доступ из PowerShell");
        Click("Настройки");
        await Task.Delay(150);
        var idle = window.GetVisualDescendants().OfType<Button>().Single(b => Equals(b.Content, "15 мин"));
        var options = ((MenuFlyout)idle.Flyout).Items.Cast<MenuItem>().Select(m => m.Header).ToArray();
        Check(options.Contains("1 час") && options.Contains("4 часа"), "Idle timer options");
        Check(Toggle().IsChecked == false, "Opt-in");
        Toggle().IsChecked = true;
        await Task.Delay(120);
        Check(Toggle().IsChecked == true, "Pipe start");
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
            if (!ready()) throw new Exception("PowerShell step failed: " +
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
            if (await read != "next") throw new Exception("PowerShell did not complete: " +
                (shell.HasExited ? await shell.StandardError.ReadToEndAsync() : Active().Title));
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
            Toggle().IsChecked = true;
            await ps.StandardInput.WriteLineAsync("continue");
            await Prompt(ps, "Отклонить");
            await Wait(ps, () => ps.HasExited);
            Check(ps.ExitCode == 0, "Revoke");
            Console.WriteLine("PASS: " + exe + " live consent, reuse, denial, locked vault, credential and revocation");
        }
        finally { if (!ps.HasExited) ps.Kill(); }
    }
}
#endif
