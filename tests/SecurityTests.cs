using Skopka.Studio;
using System.Security.Cryptography;
using System.Security.AccessControl;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Threading;
using Avalonia.VisualTree;

internal static class SecurityTests
{
    [DllImport("advapi32.dll", EntryPoint = "SetFileSecurityW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool SetFileSecurity(string path, uint information, byte[] descriptor);

    internal static void WindowsAcl()
    {
        if (!OperatingSystem.IsWindows()) return;
        const string aces = "(A;ID;FA;;;SY)(A;ID;FA;;;BA)";
        static bool Equal(string a, string b) => AtomicFile.SameDacl(new(a), new(b));
        if (!Equal("D:" + aces, "D:AI" + aces) || !Equal("D:AI" + aces, "D:" + aces))
            throw new Exception("AI normalization rejected");
        foreach (var changed in new[] {
            "D:P" + aces, "D:AR" + aces, "D:" + aces.Replace("FA", "FR"),
            "D:" + aces.Replace("ID", "CI"), "D:" + aces.Replace(";ID;", ";;"),
            "D:" + aces.Replace("(A;", "(D;"), "D:" + aces.Replace("BA", "BU"),
            "D:" + aces + "(A;ID;FR;;;BU)", "D:(A;ID;FA;;;BA)(A;ID;FA;;;SY)", "D:" })
            if (Equal("D:AI" + aces, changed)) throw new Exception("Unexpected DACL accepted: " + changed);
        Console.WriteLine("PASS: AI only, protection, inheritance, mask, allow/deny, SID, extra and reordered ACEs");
        var dir = Directory.CreateTempSubdirectory("studio-acl-");
        try
        {
            var vault = Path.Combine(dir.FullName, "vault.bin");
            var file = new FileInfo(Path.Combine(dir.FullName, "projects.json"));
            var store = new ProjectStore(vault);
            var project = new PublicProject(Guid.NewGuid(), "Work", "", "#5595E8", []);
            store.Write(new ProjectCatalog([project], [], null));
            // Use an ordinary inherited file, then emulate a legacy DACL without AI.
            var inherited = Path.Combine(dir.FullName, "inherited");
            File.WriteAllBytes(inherited, File.ReadAllBytes(file.FullName));
            File.Move(inherited, file.FullName, true);
            const AccessControlSections access = AccessControlSections.Access;
            string ReadAcl() => file.GetAccessControl(access).GetSecurityDescriptorSddlForm(access);
            var original = ReadAcl().Replace("D:AI(", "D:(");
            var descriptor = new RawSecurityDescriptor(original);
            var bytes = new byte[descriptor.BinaryLength];
            descriptor.GetBinaryForm(bytes, 0);
            if (!SetFileSecurity(file.FullName, 4, bytes))
                throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
            if (ReadAcl() != original || !original.Contains(";ID;")) throw new Exception("Legacy ACL fixture failed");
            Console.WriteLine("Legacy projects.json with inherited ACEs and no AI");
            AtomicFile.WriteConfiguration(file.FullName, File.ReadAllBytes(file.FullName), true);
            if (ReadAcl().Replace("D:AI(", "D:(") != original) throw new Exception("Configuration ACL lost");
            Console.WriteLine("PASS: inherited configuration ACL, AI=" + ReadAcl().StartsWith("D:AI"));
            store.Write(store.Catalog with { SelectedProject = project.Id });
            var tightened = file.GetAccessControl(access);
            if (new ProjectStore(vault).Catalog.SelectedProject != project.Id || !tightened.AreAccessRulesProtected ||
                tightened.GetAccessRules(true, true, typeof(System.Security.Principal.SecurityIdentifier)).Count != 1)
                throw new Exception("Project selection or private ACL lost");
            Console.WriteLine("PASS: inherited projects.json becomes private after selection");
            var saved = File.ReadAllBytes(file.FullName);
            var savedAcl = ReadAcl();
            try
            {
                AtomicFile.Write(file.FullName, [9], check: () => throw new IOException("fixture"));
                throw new Exception("Pre-commit failure ignored");
            }
            catch (IOException ex) when (ex.Message == "fixture") { }
            if (!File.ReadAllBytes(file.FullName).SequenceEqual(saved) || ReadAcl() != savedAcl ||
                dir.GetFiles().Any(f => f.Name.StartsWith("projects.json.", StringComparison.Ordinal))) throw new Exception("Failed write left changes");
            using var manager = new SecretManager(vault);
            manager.Create("fixture password");
            var vaultFile = new FileInfo(vault);
            var protectedAcl = vaultFile.GetAccessControl(access);
            if (!protectedAcl.AreAccessRulesProtected) throw new Exception("Unprotected vault");
            manager.AddSecret("Work", "fixture", "value");
            if (!Equal(protectedAcl.GetSecurityDescriptorSddlForm(access),
                vaultFile.GetAccessControl(access).GetSecurityDescriptorSddlForm(access)))
                throw new Exception("Protected vault ACL changed");
            manager.SelectProject(null);
            manager.SelectProject(project.Id);
            if (manager.CurrentProject?.Id != project.Id) throw new Exception("Project not selected");
            Console.WriteLine("PASS: failed write, cleanup, protected encrypted vault and project switching");
        }
        finally { dir.Delete(true); }
    }

    [DllImport("libc", SetLastError = true)]
    private static extern int setxattr(string path, string key, byte[] value, nuint length, int flags);
    [DllImport("libc", SetLastError = true)]
    private static extern nint getxattr(string path, string key, byte[] value, nuint length);
    [DllImport("libc")]
    private static extern int link(string existing, string path);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CreateHardLinkW(string path, string existing, nint security);

    internal static void AtomicFiles()
    {
        WindowsAcl();
        var dir = Directory.CreateTempSubdirectory("studio-files-");
        try
        {
            string file = Path.Combine(dir.FullName, "config.json");
            static void Rejected(Action write)
            {
                try { write(); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return; }
                throw new Exception("Unsafe overwrite accepted");
            }
            static string Tool(string command, params string[] args)
            {
                var info = new ProcessStartInfo(command) { RedirectStandardOutput = true, UseShellExecute = false };
                foreach (var arg in args) info.ArgumentList.Add(arg);
                using var process = Process.Start(info)!;
                var text = process.StandardOutput.ReadToEnd();
                process.WaitForExit();
                if (process.ExitCode != 0) throw new Exception(command);
                return text.Trim();
            }

            AtomicFile.WriteConfiguration(file, [1], false);
            Rejected(() => AtomicFile.WriteConfiguration(file, [2], false));
            Rejected(() => AtomicFile.WriteConfiguration(file, [2], true, () => throw new IOException("fixture")));
            if (File.ReadAllBytes(file)[0] != 1) throw new Exception("Original damaged");
            var before = File.GetAttributes(file);
            File.SetAttributes(file, before | FileAttributes.ReadOnly);
            try
            {
                Rejected(() => AtomicFile.WriteConfiguration(file, [2], true));
                Rejected(() => AtomicFile.Write(file, [2]));
                if (!File.GetAttributes(file).HasFlag(FileAttributes.ReadOnly) || File.ReadAllBytes(file)[0] != 1)
                    throw new Exception("Read-only file changed");
            }
            finally { File.SetAttributes(file, before); }
            Console.WriteLine("PASS: read-only destination preserved for both policies");
            if (OperatingSystem.IsWindows())
            {
                File.SetAttributes(file, FileAttributes.Hidden);
                AtomicFile.WriteConfiguration(file, [1], true);
                if (!File.GetAttributes(file).HasFlag(FileAttributes.Hidden)) throw new Exception("Hidden flag lost");
                File.WriteAllText(file + ":fixture", "stream");
                Rejected(() => AtomicFile.WriteConfiguration(file, [2], true));
                if (File.ReadAllText(file + ":fixture") != "stream") throw new Exception("Lost ADS");
                File.Delete(file + ":fixture");
                Console.WriteLine("PASS: Windows hidden flag and alternate stream refusal");
            }
            else
            {
                var mode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
                if (File.GetUnixFileMode(file) != mode) throw new Exception("Non-private new file");
                File.SetUnixFileMode(file, mode | UnixFileMode.GroupRead | UnixFileMode.UserExecute);
                var identity = OperatingSystem.IsMacOS() ? Tool("/usr/bin/stat", "-f", "%u:%g:%p", file)
                    : Tool("/usr/bin/stat", "-c", "%u:%g:%a", file);
                AtomicFile.WriteConfiguration(file, [1], true);
                if (identity != (OperatingSystem.IsMacOS() ? Tool("/usr/bin/stat", "-f", "%u:%g:%p", file)
                    : Tool("/usr/bin/stat", "-c", "%u:%g:%a", file))) throw new Exception("Owner, group or mode changed");
                var symlink = file + ".link";
                File.CreateSymbolicLink(symlink, file);
                Rejected(() => AtomicFile.WriteConfiguration(symlink, [2], true));
                Rejected(() => AtomicFile.Write(symlink, [2]));
                if (new FileInfo(symlink).LinkTarget != file) throw new Exception("Symlink lost");
                File.CreateSymbolicLink(file + ".dangling", file + ".absent");
                Rejected(() => AtomicFile.Write(file + ".dangling", [2]));
                if (OperatingSystem.IsLinux())
                {
                    static void Set(string file, string name, byte[] value)
                    {
                        if (setxattr(file, name, value, (nuint)value.Length, 0) != 0)
                            throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
                    }
                    static byte[] Get(string file, string name)
                    {
                        var buffer = new byte[4096];
                        int n = (int)getxattr(file, name, buffer, (nuint)buffer.Length);
                        if (n < 0 && Marshal.GetLastWin32Error() == 61) return [];
                        if (n < 0) throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
                        return buffer[..n];
                    }
                    // Linux ACL version 2: owner, named user, owning group, mask, others.
                    static byte[] Acl(uint user) => new uint[] { 2, 0x00070001, uint.MaxValue, 0x00040002, user,
                        4, uint.MaxValue, 0x00040010, uint.MaxValue, 0x20, uint.MaxValue }.SelectMany(BitConverter.GetBytes).ToArray();
                    const string access = "system.posix_acl_access";
                    Set(dir.FullName, "system.posix_acl_default", Acl(12346));
                    Set(file, access, Acl(12345));
                    Set(file, "user.studio", [0, 3, 0, 255]);
                    var label = Get(file, "security.selinux");
                    AtomicFile.WriteConfiguration(file, [1], true);
                    if (!Get(file, access).SequenceEqual(Acl(12345)) ||
                        !Get(file, "user.studio").SequenceEqual(new byte[] { 0, 3, 0, 255 }) ||
                        !Get(file, "security.selinux").SequenceEqual(label)) throw new Exception("Linux metadata mismatch");
                    Console.WriteLine("PASS: named ACL, mask, different default ACL, binary xattr, SELinux label present=" + (label.Length > 0));
                    var state = Path.Combine(dir.FullName, "theme.txt");
                    File.WriteAllText(state, "old");
                    AtomicFile.WriteText(state, "new");
                    if (File.GetUnixFileMode(state) != mode || Get(state, access).Length != 0)
                        throw new Exception("Private file inherited grants");
                    File.SetUnixFileMode(file, mode | UnixFileMode.SetUser);
                    Rejected(() => AtomicFile.WriteConfiguration(file, [2], true));
                    File.SetUnixFileMode(file, mode);
                }
                else if (OperatingSystem.IsMacOS())
                {
                    Tool("/usr/bin/xattr", "-w", "com.skopka.fixture", "binary", file);
                    Tool("/bin/chmod", "+a", "group:staff allow read", file);
                    var acl = Tool("/bin/ls", "-le", file).Split('\n').Skip(1).ToArray();
                    AtomicFile.WriteConfiguration(file, [1], true);
                    if (acl.Length == 0 || !acl.SequenceEqual(Tool("/bin/ls", "-le", file).Split('\n').Skip(1)) ||
                        Tool("/usr/bin/xattr", "-p", "com.skopka.fixture", file) != "binary")
                        throw new Exception("macOS ACL or xattr mismatch");
                }
                Console.WriteLine("PASS: private creation, configuration uid/gid/mode, symlinks and metadata");
            }

            var hard = file + ".hard";
            if (OperatingSystem.IsWindows() ? !CreateHardLinkW(hard, file, 0) : link(file, hard) != 0)
                throw new Exception("Hard link fixture failed");
            Rejected(() => AtomicFile.WriteConfiguration(file, [2], true));
            Rejected(() => AtomicFile.Write(file, [2]));
            if (File.ReadAllBytes(file)[0] != 1 || File.ReadAllBytes(hard)[0] != 1 ||
                dir.GetFiles(".studio-*.tmp").Length != 0) throw new Exception("Link or staging cleanup failure");
            Console.WriteLine("PASS: hard links, failed commits, no overwrite and staging cleanup");
        }
        finally { dir.Delete(true); }
    }

    internal static void LinuxKeyringThreads()
    {
        // Start all readers before the writer creates its first kernel keyring.
        // A pool task may otherwise accidentally run on the writer's OS thread.
        const int count = 6;
        using var ready = new CountdownEvent(count);
        using var start = new ManualResetEventSlim();
        var sample = RandomNumberGenerator.GetBytes(32);
        SessionKey shared = null!;
        static Task Worker(Action action) => Task.Factory.StartNew(action,
            CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        var readers = Enumerable.Range(0, count).Select(i => Worker(() =>
        {
            ready.Signal();
            if (!start.Wait(TimeSpan.FromSeconds(15))) throw new TimeoutException();
            // More than 200 short-lived keys in total exercises prompt unlinking.
            for (int j = 0; j < 40; ++j)
            {
                var recovered = shared.Recover();
                try
                {
                    if (!CryptographicOperations.FixedTimeEquals(sample, recovered))
                        throw new Exception("Recovered the wrong session key");
                }
                finally { CryptographicOperations.ZeroMemory(recovered); }
                var other = new byte[32];
                other[0] = (byte)(i + 1);
                other[1] = (byte)j;
                using var independent = SessionKey.Protect(other, preferHardware: false);
                if (!independent.Recover().SequenceEqual(other)) throw new Exception("Session key isolation");
            }
        })).ToArray();
        try
        {
            if (!ready.Wait(TimeSpan.FromSeconds(15))) throw new TimeoutException();
            Worker(() => shared = SessionKey.Protect(sample, preferHardware: false)).GetAwaiter().GetResult();
            start.Set();
            Task.WhenAll(readers).WaitAsync(TimeSpan.FromSeconds(30)).GetAwaiter().GetResult();
            Worker(shared.Dispose).GetAwaiter().GetResult();
            try { shared.Recover(); throw new Exception("Disposed session key recovered"); }
            catch (CryptographicException) { }
            catch (ObjectDisposedException) { }
            Console.WriteLine("PASS: Linux keyring across pre-existing threads, parallel sessions and cross-thread disposal");
        }
        finally
        {
            shared?.Dispose();
            CryptographicOperations.ZeroMemory(sample);
        }
    }

    internal static void Check(string root)
    {
        AtomicFiles();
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
        foreach (var pin in new[] { "0421", "01234", "012345", "0123456", "01234567" })
        {
            m.EnablePin(pin);
            m.SetUsePinForSecrets(true);
            m.LockScreen();
            if (m.Resume("123") || m.Resume("abcd") || m.AttemptsLeft != 5) throw new Exception("Invalid PIN format");
            if (!m.Resume(pin) || !m.IsOpen) throw new Exception("Valid PIN rejected");
            m.LockScreen();
            for (int attempt = 1; attempt <= 5; attempt++)
            {
                var length = 3 + attempt;
                var wrong = length < pin.Length ? pin[..length] : new string('9', length);
                if (m.Resume(wrong) || m.AttemptsLeft != 5 - attempt) throw new Exception("PIN count depends on length");
            }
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

    private static async Task CheckBase64Copy()
    {
        var directory = Directory.CreateTempSubdirectory("studio-copy-");
        try
        {
            using var manager = new SecretManager(Path.Combine(directory.FullName, "vault.bin"));
            manager.Create("disposable test password");
            manager.SaveEntry(new ProjectSecret(new SecretTitle(Guid.Empty, "", "Sample", SecretKind.Login), "SGVsbG8=")
                { Details = new() { Login = "sample-user", Service = "https://example.test/" } }, []);
            manager.AddSecret("", "API", "sample-api-key");
            var studio = new StudioWindow(manager, directory.FullName);
            studio.Show();
            try
            {
                async Task Press(string name)
                {
                    var button = studio.GetVisualDescendants().OfType<Button>().Single(b => b.IsEffectivelyVisible &&
                        (Avalonia.Automation.AutomationProperties.GetName(b) == name || Equals(b.Content, name)));
                    button.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
                    await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
                }
                await Press("Мои секреты");
                var records = studio.GetVisualDescendants().OfType<ListBox>().Single(b =>
                    Avalonia.Automation.AutomationProperties.GetName(b) == "Записи");
                ListBoxItem Row(SecretKind kind) => records.Items.OfType<ListBoxItem>()
                    .Single(row => row.Tag is SecretTitle title && title.Kind == kind);
                var copyEntry = studio.GetVisualDescendants().OfType<Button>().Single(b =>
                    Avalonia.Automation.AutomationProperties.GetName(b) == "Копировать · Sample");
                if (ToolTip.GetTip(copyEntry) is not string copyTip ||
                    !new[] { "Ctrl+C", "Ctrl+Shift+C", "Ctrl+U" }.All(copyTip.Contains) ||
                    new[] { "sample-user", "SGVsbG8=", "https://example.test/" }.Any(copyTip.Contains))
                    throw new Exception("Copy tooltip should contain the shortcuts without field values");
                records.SelectedItem = Row(SecretKind.Login);
                await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
                var clipboard = studio.Clipboard!;
                async Task Shortcut(Control source, Key key, KeyModifiers modifiers = KeyModifiers.Control)
                {
                    source.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent,
                        Key = key, KeyModifiers = modifiers });
                    source.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyUpEvent,
                        Key = key, KeyModifiers = modifiers });
                    await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
                }
                await Shortcut(studio, Key.U);
                if (await clipboard.TryGetTextAsync() != "https://example.test/") throw new Exception("Ctrl+U did not copy the URL");
                await Shortcut(studio, Key.C, KeyModifiers.Control | KeyModifiers.Shift);
                if (await clipboard.TryGetTextAsync() != "sample-user") throw new Exception("Ctrl+Shift+C did not copy the login");
                await Shortcut(studio, Key.C);
                if (await clipboard.TryGetTextAsync() != "SGVsbG8=") throw new Exception("Ctrl+C did not copy the password");
                await Press("Копировать декодированный текст");
                if (await clipboard.TryGetTextAsync() != "Hello") throw new Exception("Decoded copy failed");
                var name = studio.GetVisualDescendants().OfType<TextBox>().Single(b =>
                    Avalonia.Automation.AutomationProperties.GetName(b) == "Название");
                name.SelectAll();
                await Shortcut(name, Key.C);
                if (await clipboard.TryGetTextAsync() != "Sample") throw new Exception("Ctrl+C ignored selected text");
                await Press("Копировать · Пароль");
                await clipboard.SetTextAsync("later");
                await Press("Копировать декодированный текст");
                if (await clipboard.TryGetTextAsync() != "later") throw new Exception("Replaced unrelated clipboard data");
                await Shortcut(studio, Key.Escape, KeyModifiers.None);
                if (records.SelectedItem != null) throw new Exception("Escape did not close the entry");
                await Shortcut(studio, Key.C);
                if (await clipboard.TryGetTextAsync() != "later") throw new Exception("Ctrl+C copied a closed card");
                records.SelectedItem = Row(SecretKind.Token);
                await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
                await Shortcut(studio, Key.U);
                if (await clipboard.TryGetTextAsync() != "later") throw new Exception("Ctrl+U replaced the clipboard without a URL");
                await Shortcut(studio, Key.C, KeyModifiers.Control | KeyModifiers.Shift);
                if (await clipboard.TryGetTextAsync() != "later") throw new Exception("Ctrl+Shift+C copied a token");
                await Shortcut(studio, Key.C);
                if (await clipboard.TryGetTextAsync() != "sample-api-key") throw new Exception("Ctrl+C did not copy the API key");
                var token = (SecretTitle)Row(SecretKind.Token).Tag;
                await Shortcut(studio, Key.D);
                if (!manager.Favorites.Contains(token.Id)) throw new Exception("Ctrl+D did not add the token to favorites");
                await Shortcut(studio, Key.E);
                var editor = studio.GetVisualDescendants().OfType<TextBox>().Single(b =>
                    Avalonia.Automation.AutomationProperties.GetName(b) == "Название записи");
                editor.Text = "Updated token";
                await Shortcut(editor, Key.D);
                if (!manager.Favorites.Contains(token.Id)) throw new Exception("Editor changed favorites before saving");
                await Shortcut(editor, Key.S);
                if (manager.Favorites.Contains(token.Id) || manager.ReadValue(token.Id) != "sample-api-key" ||
                    manager.AllTitles.Single(t => t.Id == token.Id).Name != "Updated token")
                    throw new Exception("Ctrl+S did not save the edited token");
                await Shortcut(studio, Key.F);
                if (!studio.GetVisualDescendants().OfType<TextBox>().Any(b => b.IsFocused &&
                    Avalonia.Automation.AutomationProperties.GetName(b) == "Поиск записей"))
                    throw new Exception("Ctrl+F did not focus entry search");
                Console.WriteLine("PASS: secret shortcuts, optional Base64 decoding and clipboard ownership");
            }
            finally { studio.Close(); }
        }
        finally { directory.Delete(true); }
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
                if (await clipboard.TryGetTextAsync() != "sample" || await secure.OwnedText() != "sample")
                    throw new Exception("Copy failed");
                secure.Clear();
                await Task.Delay(300);
                if (await clipboard.TryGetTextAsync() == "sample") throw new Exception("Clear failed");
                await secure.Copy(clipboard, "sample");
                await clipboard.SetTextAsync("later");
                if (await secure.OwnedText() != null) throw new Exception("Stale copy available for decoding");
                secure.Clear();
                await Task.Delay(300);
                if (await clipboard.TryGetTextAsync() != "later") throw new Exception("Later clipboard lost");
                await CheckBase64Copy();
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
