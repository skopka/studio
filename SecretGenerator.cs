using System.Diagnostics;
using Microsoft.DevTunnels.Ssh.Keys;
using System.Text;
using Renci.SshNet;
using Renci.SshNet.Security;
using Renci.SshNet.Common;
using System.Security.Cryptography;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Crypto.Utilities;
using Org.BouncyCastle.Security;

namespace Skopka.Studio;

internal sealed record KeyDraft((string Private, string Public) Pair, string Algorithm, string? FileName = null);

internal static class SecretGenerator
{
    internal static readonly string[] Algorithms = ["Ed25519", "RSA-4096", "ECDSA P-256"];

    public static string Password(int length, bool symbols, bool lower = true, bool upper = true,
        bool digits = true, bool excludeSimilar = true)
    {
        if (length is < 12 or > 128) throw new ArgumentOutOfRangeException(nameof(length));
        var sets = new List<string>();
        if (lower) sets.Add(excludeSimilar ? "abcdefghijkmnpqrstuvwxyz" : "abcdefghijklmnopqrstuvwxyz");
        if (upper) sets.Add(excludeSimilar ? "ABCDEFGHJKLMNPQRSTUVWXYZ" : "ABCDEFGHIJKLMNOPQRSTUVWXYZ");
        if (digits) sets.Add(excludeSimilar ? "23456789" : "0123456789");
        if (symbols) sets.Add("!@#$%&*+-=?_");
        if (sets.Count == 0) throw new ArgumentException(nameof(symbols));
        var groups = sets.ToArray();
        var alphabet = string.Concat(groups);
        Span<char> buffer = stackalloc char[length];
        try
        {
            for (int i = 0; i < length; i++)
            {
                var set = i < groups.Length ? groups[i] : alphabet;
                buffer[i] = set[RandomNumberGenerator.GetInt32(set.Length)];
            }
            RandomNumberGenerator.Shuffle(buffer);
            return new string(buffer);
        }
        finally { buffer.Clear(); }
    }

    public static string Token()
    {
        Span<byte> bytes = stackalloc byte[32];
        RandomNumberGenerator.Fill(bytes);
        try { return Convert.ToHexStringLower(bytes); }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    public static (string Private, string Public) Ssh(string algorithm)
    {
        if (algorithm == "Ed25519")
        {
            var key = new Ed25519PrivateKeyParameters(new SecureRandom());
            return EncodeEd25519(key);
        }
        using AsymmetricAlgorithm pair = algorithm switch
        {
            "RSA-4096" => RSA.Create(4096),
            "ECDSA P-256" => ECDsa.Create(ECCurve.NamedCurves.nistP256),
            _ => throw new ArgumentException(nameof(algorithm))
        };
        return EncodePem(pair);
    }

    private static (string Private, string Public) EncodeEd25519(Ed25519PrivateKeyParameters key)
    {
        var encoded = OpenSshPrivateKeyUtilities.EncodePrivateKey(key);
        try
        {
            var pub = OpenSshPublicKeyUtilities.EncodePublicKey(key.GeneratePublicKey());
            return (PemEncoding.WriteString("OPENSSH PRIVATE KEY", encoded) + "\n",
                "ssh-ed25519 " + Convert.ToBase64String(pub));
        }
        finally { CryptographicOperations.ZeroMemory(encoded); }
    }

    private static (string Private, string Public) EncodePem(AsymmetricAlgorithm pair)
    {
        var publicBlob = OpenSshPublicKeyUtilities.EncodePublicKey(PublicKeyFactory.CreateKey(pair.ExportSubjectPublicKeyInfo()));
        var prefix = pair is RSA ? "ssh-rsa " : "ecdsa-sha2-nistp256 ";
        var pem = pair is RSA rsa ? rsa.ExportRSAPrivateKeyPem() : ((ECDsa)pair).ExportECPrivateKeyPem();
        return (pem + "\n", prefix + Convert.ToBase64String(publicBlob));
    }

    private static string Tool(string name)
    {
        if (OperatingSystem.IsWindows()) name += ".exe";
        var local = Path.Combine(AppContext.BaseDirectory, name);
        if (!File.Exists(local) && OperatingSystem.IsLinux())
            local = File.Exists("/usr/local/bin/" + name) ? "/usr/local/bin/" + name : "/usr/bin/" + name;
        return local;
    }

    public static async Task<byte[]> ReadKeyFile(string path)
    {
        try
        {
            await using var file = File.OpenRead(path);
            if (file.Length is <= 0 or > 1024 * 1024) throw new IOException();
            var data = new byte[file.Length];
            try { await file.ReadExactlyAsync(data); return data; }
            catch { CryptographicOperations.ZeroMemory(data); throw; }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        { throw new InvalidDataException(Ui.Text("Выберите доступный файл ключа размером до 1 МБ.")); }
    }

    // A null result requests a passphrase. Only normalized key material reaches the editor.
    public static async Task<KeyDraft?> Import(byte[] data, SecretKind kind, string? password = null)
    {
        if (password == "") return null;
        try
        {
            if (kind == SecretKind.Ssh) return await Task.Run(() => ImportSsh(data, password));
            var encrypted = data.AsSpan().StartsWith("age-encryption.org/v1"u8) ||
                data.AsSpan().StartsWith("-----BEGIN AGE ENCRYPTED FILE-----"u8);
            if (encrypted && password == null) return null;
            var text = encrypted ? await RunAgeTool("age", ["-d", "-j", "batchpass"], data, password)
                : Encoding.UTF8.GetString(data);
            var lines = text.TrimStart('\uFEFF').Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
                .Where(line => !line.StartsWith('#')).ToArray();
            if (lines.Length != 1 || !lines[0].StartsWith("AGE-SECRET-KEY-1", StringComparison.Ordinal))
                throw new InvalidDataException(Ui.Text("Выберите файл с одним приватным ключом age X25519."));
            var input = Encoding.UTF8.GetBytes(lines[0] + "\n");
            try
            {
                var recipient = (await RunAgeTool("age-keygen", ["-y"], input)).Trim();
                if (!recipient.StartsWith("age1", StringComparison.Ordinal)) throw new FormatException();
                return new KeyDraft((lines[0], recipient), "X25519");
            }
            finally { CryptographicOperations.ZeroMemory(input); }
        }
        catch (SshPassPhraseNullOrEmptyException) when (password == null) { return null; }
        catch (InvalidDataException) when (kind == SecretKind.Age) { throw; }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            throw new InvalidDataException(Ui.Text(password == null
                ? "Не удалось прочитать приватный ключ. Проверьте формат файла."
                : "Неверный пароль или повреждённый ключ."));
        }
    }

    private static KeyDraft? ImportSsh(byte[] data, string? password)
    {
        if (password == null && (data.AsSpan().IndexOf("-----BEGIN ENCRYPTED PRIVATE KEY-----"u8) >= 0 ||
            data.AsSpan().IndexOf("Proc-Type: 4,ENCRYPTED"u8) >= 0)) return null;
        using var stream = new MemoryStream(data, writable: false);
        using var file = new PrivateKeyFile(stream, password);
        switch (file.Key)
        {
            case ED25519Key ed:
                return new KeyDraft(EncodeEd25519(new Ed25519PrivateKeyParameters(ed.PrivateKey, 0)), "Ed25519");
            case EcdsaKey ec:
                return new KeyDraft(EncodePem(ec.Ecdsa), $"ECDSA P-{ec.Ecdsa.KeySize}");
            case RsaKey rsa:
                static Org.BouncyCastle.Math.BigInteger Number(System.Numerics.BigInteger value) =>
                    new(1, value.ToByteArray(isUnsigned: true, isBigEndian: true));
                var key = new RsaPrivateCrtKeyParameters(Number(rsa.Modulus), Number(rsa.Exponent), Number(rsa.D),
                    Number(rsa.P), Number(rsa.Q), Number(rsa.DP), Number(rsa.DQ), Number(rsa.InverseQ));
                using (var pair = RSA.Create(DotNetUtilities.ToRSAParameters(key)))
                    return new KeyDraft(EncodePem(pair), $"RSA-{pair.KeySize}");
            default: throw new NotSupportedException();
        }
    }

    internal static async Task<string> ProtectPrivateKey(SecretKind kind, string key, string password)
    {
        ArgumentException.ThrowIfNullOrEmpty(password);
        if (kind == SecretKind.Age)
        {
            var bytes = Encoding.UTF8.GetBytes(key.Trim() + "\n");
            try { return await RunAgeTool("age", ["-a", "-e", "-j", "batchpass"], bytes, password); }
            finally { CryptographicOperations.ZeroMemory(bytes); }
        }
        if (kind != SecretKind.Ssh) throw new ArgumentException(nameof(kind));
        return await Task.Run(() =>
        {
            var format = new OpenSshKeyFormatter { KdfRounds = 64 };
            KeyData plain;
            if (key.StartsWith("-----BEGIN OPENSSH PRIVATE KEY-----", StringComparison.Ordinal))
            {
                if (!KeyData.TryDecodePem(key, out plain)) throw new FormatException();
            }
            else
            {
                using var pair = Microsoft.DevTunnels.Ssh.KeyPair.ImportKey(key);
                plain = format.Export(pair, true);
            }
            try { return PemEncoding.WriteString("OPENSSH PRIVATE KEY", format.Encrypt(plain, password).Data) + "\n"; }
            finally { CryptographicOperations.ZeroMemory(plain.Data); }
        });
    }

    internal static void WriteKey(string path, string value, bool isPrivate)
    {
        // Create with restricted permissions, never truncate an existing key or follow a destination symlink.
        FileStream Create()
        {
            if (isPrivate && OperatingSystem.IsWindows())
            {
                using var user = System.Security.Principal.WindowsIdentity.GetCurrent();
                var acl = new System.Security.AccessControl.FileSecurity();
                acl.SetAccessRuleProtection(true, false);
                acl.AddAccessRule(new System.Security.AccessControl.FileSystemAccessRule(user.User!,
                    System.Security.AccessControl.FileSystemRights.FullControl, System.Security.AccessControl.AccessControlType.Allow));
                return new FileInfo(path).Create(FileMode.CreateNew, System.Security.AccessControl.FileSystemRights.Write,
                    FileShare.None, 4096, FileOptions.None, acl);
            }
            var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
            if (isPrivate && !OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            return new FileStream(path, options);
        }
        ArgumentException.ThrowIfNullOrWhiteSpace(value);
        using var output = Create();
        var bytes = Encoding.UTF8.GetBytes(value.TrimEnd('\r', '\n') + "\n");
        try { output.Write(bytes); output.Flush(true); }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    private static async Task<string> RunAgeTool(string name, string[] arguments, byte[] input, string? password = null)
    {
        var path = Tool(name);
        var start = new ProcessStartInfo(path)
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true,
            RedirectStandardOutput = true, RedirectStandardError = true, StandardOutputEncoding = Encoding.UTF8,
            WorkingDirectory = Path.GetDirectoryName(path)!
        };
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        if (password != null)
        {
            var plugin = Tool("age-plugin-batchpass");
            if (!File.Exists(path) || !File.Exists(plugin))
                throw new InvalidDataException(Ui.Text("Для защищённого файла нужны age и age-plugin-batchpass."));
            start.Environment["PATH"] = Path.GetDirectoryName(plugin);
            start.Environment.Remove("AGE_PASSPHRASE_FD");
            start.Environment["AGE_PASSPHRASE"] = password;
        }
        else if (!File.Exists(path)) throw new InvalidDataException(Ui.Text("Не удалось создать ключ age. Проверьте установку age-keygen."));
        using var process = Process.Start(start) ?? throw new IOException();
        start.Environment.Remove("AGE_PASSPHRASE");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        try
        {
            var output = process.StandardOutput.ReadToEndAsync(timeout.Token);
            var errors = process.StandardError.ReadToEndAsync(timeout.Token);
            await process.StandardInput.BaseStream.WriteAsync(input, timeout.Token);
            process.StandardInput.Close();
            await process.WaitForExitAsync(timeout.Token);
            await errors;
            var result = await output;
            if (process.ExitCode != 0) throw new FormatException();
            return result;
        }
        finally { if (!process.HasExited) process.Kill(entireProcessTree: true); }
    }

    public static async Task<(string Private, string Public)> Age()
    {
        var local = Tool("age-keygen");
        var start = new ProcessStartInfo(local)
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true,
            RedirectStandardError = true, ArgumentList = { "-pq=false" }
        };
        try
        {
            return await GenerateAge(start);
        }
        catch (System.ComponentModel.Win32Exception)
        {
            throw new InvalidOperationException(Ui.Text("Не удалось создать ключ age. Проверьте установку age-keygen."));
        }
    }

    private static async Task<(string Private, string Public)> GenerateAge(ProcessStartInfo start)
    {
        using var process = Process.Start(start) ?? throw new IOException();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var stop = timeout.Token.Register(() =>
        {
            try { process.Kill(); }
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { }
        });
        var output = process.StandardOutput.ReadToEndAsync();
        var errors = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync(timeout.Token);
        var diagnostic = await errors;
        if (process.ExitCode != 0 && start.ArgumentList.Count > 0 &&
            diagnostic.Contains("flag provided but not defined", StringComparison.Ordinal))
        {
            start.ArgumentList.Clear();
            return await GenerateAge(start);
        }
        var lines = (await output).Split('\n', StringSplitOptions.TrimEntries);
        var secret = lines.FirstOrDefault(l => l.StartsWith("AGE-SECRET-KEY-1", StringComparison.Ordinal));
        const string prefix = "# public key: ";
        var pub = lines.FirstOrDefault(l => l.StartsWith(prefix + "age1", StringComparison.Ordinal));
        if (process.ExitCode == 0 && secret != null && pub != null) return (secret, pub[prefix.Length..]);
        throw new InvalidOperationException(Ui.Text("Не удалось создать ключ age. Проверьте установку age-keygen."));
    }
}
