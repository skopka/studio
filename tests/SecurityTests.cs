using Skopka.Studio;
using System.Security.AccessControl;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Input.Platform;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Threading;

internal static class SecurityTests
{
    internal static void Check(string root)
    {
        foreach (var backend in new[] { "hc_vault", "kms", "pgp", "key_groups", "azure_kv", "gcp_kms" })
        {
            var json = """{"sops":{"age":[{"recipient":"test"}],"mac":"test","BACKEND":[{}]}}""".Replace("BACKEND", backend);
            foreach (var (source, format) in new[] { (json, "JSON"), (json, "YAML"),
                ($"sops_mac=x\nsops_age__list_0__map_recipient=x\nsops_{backend}__list_0__map_id=x", ".env"),
                ($"[sops]\nmac=x\nage__list_0__map_recipient=x\n{backend}__list_0__map_id=x", "INI") })
            {
                try { Configuration.CheckLocalAge(source, format); throw new Exception("Remote provider accepted"); }
                catch (InvalidDataException) { }
            }
        }
        Configuration.CheckLocalAge("{\"data\":\"" + new string('a', 2_000_001) +
            "\",\"sops\":{\"age\":[{\"recipient\":\"test\"}],\"mac\":\"test\"}}", "JSON");
        try { Configuration.CheckLocalAge("""{"sops":{},"sops":{"mac":"x","age":[{"recipient":"test"}]}}""", "JSON");
            throw new Exception("Duplicate metadata"); }
        catch (InvalidDataException) { }
        using var sink = new MemoryStream();
        try
        {
            LocalAgent.SendIdentity(sink, new AgentSnapshot(AgentMode.OpenSsh, "fixture", true, [], 10),
                AgentMode.OpenSsh, 11, "fixture", default).GetAwaiter().GetResult();
            throw new Exception("Changed peer accepted");
        }
        catch (InvalidOperationException) when (sink.Length == 0) { }
        var process = new ProcessStartInfo();
        process.Environment["VAULT_TOKEN"] = "fixture";
        process.Environment["SOPS_HC_VAULT_ALLOWLIST"] = "*";
        SecretDocument.RestrictEnvironment(process);
        if (process.Environment.ContainsKey("VAULT_TOKEN") || process.Environment["SOPS_HC_VAULT_ALLOWLIST"] != "none")
            throw new Exception("SOPS environment");
        var dir = Directory.CreateDirectory(Path.Combine(root, "security")).FullName;
        foreach (var name in new[] { "age", "age-plugin-batchpass", "age-keygen", "sops" })
        {
            var fake = Path.Combine(dir, name + (OperatingSystem.IsWindows() ? ".exe" : ""));
            File.WriteAllText(fake, "fixture");
            try { using var binary = SecurityTools.Verify(fake); throw new Exception("Untrusted tool"); }
            catch (InvalidDataException) { }
        }
        var file = Path.Combine(dir, "plain.json");
        AtomicFile.Write(file, [1], false);
        if (OperatingSystem.IsWindows())
        {
            var acl = new FileInfo(file).GetAccessControl();
            var before = acl.GetSecurityDescriptorSddlForm(AccessControlSections.Access);
            using (var staging = AtomicFile.CreatePrivate(file + ".staged"))
            {
                if (staging.Length != 0 || new FileInfo(file + ".staged").GetAccessControl()
                    .GetSecurityDescriptorSddlForm(AccessControlSections.Access) != before)
                    throw new Exception("Permissions before first write");
            }
            if (!acl.AreAccessRulesProtected || acl.GetAccessRules(true, true, typeof(System.Security.Principal.SecurityIdentifier)).Count != 1)
                throw new Exception("Initial DACL");
            AtomicFile.Write(file, [2]);
            if (before != new FileInfo(file).GetAccessControl().GetSecurityDescriptorSddlForm(AccessControlSections.Access))
                throw new Exception("DACL changed");
            using (File.OpenRead(file))
            {
                try { AtomicFile.Write(file, [3]); throw new Exception("Shared file replaced"); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
            if (File.ReadAllBytes(file)[0] != 2) throw new Exception("Write failure changed file");
        }
        else if ((File.GetUnixFileMode(file) & (UnixFileMode.OtherRead | UnixFileMode.GroupRead)) != 0)
            throw new Exception("Public export");
        File.WriteAllText(file + ".inherited", "test");
        AtomicFile.Write(file + ".inherited", [3]);
        using var m = new SecretManager(Path.Combine(dir,"vault.bin"));
        m.Create("test master password");
        foreach (var pin in new[] { "0421", "012345" })
        {
            m.EnablePin(pin);
            m.SetUsePinForSecrets(true);
            m.LockScreen();
            if (pin.Length == 6 && (m.Resume("0123") || m.AttemptsLeft != 5)) throw new Exception("PIN prefix");
            for (int attempt = 1; attempt <= 5; attempt++)
                if (m.Resume(new string('9',pin.Length)) || m.AttemptsLeft != 5-attempt) throw new Exception("PIN count");
            if (m.CanResumeVault || m.ScreenLocked || m.Resume(pin)) throw new Exception("PIN exhausted");
            m.Unlock("test master password");
            m.UpdatePin(pin,null);
        }
        var firstCopy = SecureClipboard.Create("fixture", true);
        if (firstCopy.Formats.Count != 4 || !SecureClipboard.Owns(firstCopy, firstCopy, 1, 1) ||
            SecureClipboard.Owns(firstCopy, firstCopy, 1, 2) || SecureClipboard.Owns(firstCopy, new object(), 1, 1))
            throw new Exception("Clipboard changed");
        var original = m.AddSecret("A", "name", "old");
        var project = m.Projects.Single(p => p.Name == "A");
        var backup = Path.Combine(dir, "copy.skopka");
        m.Export(backup, "test backup password", [project.Id], false);
        var archive = Vault.ReadExport(backup, "test backup password");
        m.SaveEntry(new ProjectSecret(original with { Project = "B" }, "new"), []);
        var plan = m.PlanImport(archive, false);
        if (plan.Skipped != 1 || plan.Changes.Length != 1) throw new Exception("Binding preview");
        m.ApplyImport(plan, false);
        m.Import(archive, false);
        if (m.ExportCount([project.Id], false) != 0) throw new Exception("Skipped entry rebound");
        m.ApplyImport(m.PlanImport(archive, false), true);
        if (m.ExportCount([project.Id], false) != 1 || m.ReadValue(original.Id) != "new") throw new Exception("Explicit binding");
        var other = new SecretTitle(Guid.NewGuid(), "", "second");
        var linked = archive with { Secrets = [..archive.Secrets, new ProjectSecret(other, "another")],
            Links = [new SecretLink(original.Id, other.Id)] };
        var links = m.PlanImportAsync(linked, false, default).GetAwaiter().GetResult();
        if (links.Changes.Length != 1 || links.Default.Links.Length != 0 || links.WithBindings?.Links.Length != 1)
            throw new Exception("Skipped entry linked");
        try { m.PlanImportAsync(linked, false, new CancellationToken(true)).GetAwaiter().GetResult();
            throw new Exception("Cancelled preview"); }
        catch (OperationCanceledException) { }
        var catalog = Path.Combine(dir, "projects.json");
        var vault = Path.Combine(dir, "vault.bin");
        var prior = File.ReadAllBytes(vault);
        m.AddSecret("B", "recent", "test");
        var latest = File.ReadAllBytes(vault);
        var publicCopy = File.ReadAllBytes(catalog);
        File.WriteAllBytes(vault, prior);
        try { m.AddSecret("C", "conflict", "temp"); throw new Exception("Stale save"); }
        catch (IOException) { }
        if (!File.ReadAllBytes(vault).SequenceEqual(prior) || !File.ReadAllBytes(catalog).SequenceEqual(publicCopy))
            throw new Exception("Stale save modified files");
        File.WriteAllBytes(vault, latest);
        var store = new ProjectStore(vault);
        File.AppendAllText(catalog, " ");
        try { store.Write(store.Catalog); throw new Exception("Stale public catalog"); }
        catch (IOException) { }
        if (File.ReadAllBytes(catalog).Length != publicCopy.Length+1) throw new Exception("Lost external edit");
        File.WriteAllBytes(catalog, publicCopy);
        var change = store.Catalog with { SelectedProject = project.Id };
        try { store.Commit(vault, latest, prior, change, () => throw new IOException("test")); throw new Exception("Expected rollback"); }
        catch (IOException) { }
        if (!publicCopy.SequenceEqual(File.ReadAllBytes(catalog))) throw new Exception("Catalog rollback");
        m.Lock();
        using (var suspended = new Vault(vault, "test master password", false))
        {
            suspended.Suspend();
            File.WriteAllBytes(vault, prior);
            try { suspended.Restore(); throw new Exception("Stale resume"); }
            catch (IOException) { }
            File.WriteAllBytes(vault, latest);
            suspended.Restore();
        }
        var changed = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(change);
        var journal = new { Before = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(latest)),
            After = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(prior)), Previous = publicCopy, Proposed = changed };
        File.WriteAllBytes(catalog + ".pending", System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(journal));
        File.WriteAllBytes(catalog, changed);
        _ = new ProjectStore(vault);
        if (!publicCopy.SequenceEqual(File.ReadAllBytes(catalog)) || File.Exists(catalog + ".pending")) throw new Exception("Interrupted save");
        File.WriteAllBytes(catalog + ".pending", System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(journal));
        File.WriteAllBytes(vault, prior);
        _ = new ProjectStore(vault);
        if (!changed.SequenceEqual(File.ReadAllBytes(catalog)) || File.Exists(catalog + ".pending"))
            throw new Exception("Interrupted commit after vault replacement");
        File.WriteAllBytes(vault, latest);
        File.WriteAllBytes(catalog, publicCopy);
        foreach (var (header, limit) in new[] { ("SKPEX001"u8.ToArray(), ImportSafety.StudioLimit),
            (new byte[] {3, 0xd9, 0xa2, 0x9a, 0x67, 0xfb, 0x4b, 0xb5}, ImportSafety.KeePassLimit) })
        {
            var oversized = Path.Combine(dir, "oversized");
            using (var stream = File.Create(oversized)) { stream.Write(header); stream.SetLength(limit+1); }
            try { m.ReadTransfer(oversized, "fixture"); throw new Exception("Large transfer accepted"); }
            catch (InvalidDataException) { }
        }
        try { m.ReadTransfer(backup, "fixture", new CancellationToken(true)); throw new Exception("Cancelled read"); }
        catch (OperationCanceledException) { }
        if (!latest.SequenceEqual(File.ReadAllBytes(vault))) throw new Exception("Failed import changed vault");
        Console.WriteLine("PASS: clipboard, PIN, stale writes, catalog recovery, import limits, SSH peer and tool integrity");
        Console.WriteLine("PASS: local SOPS policy, private writes and merge scope");
    }
}

// Run only on a disposable Xvfb display with its own clipboard and session bus.
public sealed class ClipboardCheck : Avalonia.Application
{
    [DllImport("libX11.so.6")] private static extern nint XOpenDisplay(nint name);
    [DllImport("libX11.so.6")] private static extern nint XInternAtom(nint display, string name, int onlyIfExists);
    [DllImport("libX11.so.6")] private static extern int XCloseDisplay(nint display);

    internal static int Run()
    {
        // Fresh Xvfb has no desktop to register standard clipboard atoms before Avalonia starts.
        var display = XOpenDisplay(0);
        if (display == 0) throw new Exception("Missing Xvfb");
        try
        {
            foreach (var atom in new[] { "CLIPBOARD", "CLIPBOARD_MANAGER", "UTF8_STRING", "TARGETS", "TEXT", "INCR", "SAVE_TARGETS" })
                XInternAtom(display, atom, 0);
            return Avalonia.AppBuilder.Configure<ClipboardCheck>().UsePlatformDetect().StartWithClassicDesktopLifetime([]);
        }
        finally { XCloseDisplay(display); }
    }

    public override void OnFrameworkInitializationCompleted()
    {
        Styles.Add(new Avalonia.Themes.Fluent.FluentTheme());
        var lifetime = (IClassicDesktopStyleApplicationLifetime)ApplicationLifetime!;
        var window = lifetime.MainWindow = new Window();
        window.Opened += async (_, _) =>
        {
            try
            {
                await Task.Delay(350);
                var clipboard = window.Clipboard!;
                var secure = new SecureClipboard();
                await secure.Copy(clipboard, "sample");
                if (await clipboard.TryGetTextAsync() != "sample") throw new Exception("Copy failed");
                secure.Clear();
                await Task.Delay(300);
                if (await clipboard.TryGetTextAsync() == "sample") throw new Exception("Clear failed");
                await secure.Copy(clipboard, "sample");
                await clipboard.SetTextAsync("later");
                secure.Clear();
                await Task.Delay(300);
                if (await clipboard.TryGetTextAsync() != "later") throw new Exception("Later clipboard lost");
                await secure.Copy(clipboard, "timed");
                await Task.Delay(TimeSpan.FromSeconds(31));
                if (await clipboard.TryGetTextAsync() == "timed") throw new Exception("Clipboard timer failed");
                var dialog = new Window();
                Dispatcher.UIThread.Post(() => dialog.Close(true));
                if (!await dialog.ShowDialog<bool>(window)) throw new Exception("Modal dialog");
                Console.WriteLine("PASS: isolated X11 clipboard cleanup, subsequent copy and modal dialog");
                lifetime.Shutdown(0);
            }
            catch (Exception ex) { Console.Error.WriteLine(ex); lifetime.Shutdown(1); }
        };
        base.OnFrameworkInitializationCompleted();
    }
}
