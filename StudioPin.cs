using System.Security.Cryptography;

namespace Skopka.Studio;

internal sealed class StudioPin(string path)
{
    internal const int MinLength = 4;
    internal const int MaxLength = 8;

    internal static bool IsValid(string pin) =>
        pin.Length is >= MinLength and <= MaxLength && pin.All(char.IsAsciiDigit);

    public bool Exists => File.Exists(path);

    public PinVerifier? Read()
    {
        var verifier = Read(out var legacy);
        if (!legacy) return verifier;
        // Re-read under the writer lock so a concurrent PIN change wins.
        try
        {
            using var lease = AcquireLease();
            verifier = Read(out legacy);
            if (legacy && verifier != null) Write(verifier.Salt, verifier.Hash, verifier.Hello, true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or CryptographicException)
        {
            // A read-only profile can still authenticate. Never return a stale verifier.
            return Read(out _);
        }
        return verifier;
    }

    private PinVerifier? Read(out bool legacy)
    {
        legacy = false;
        if (!Exists) return null;
        var data = File.ReadAllBytes(path);
        if (OperatingSystem.IsWindows() && data.Length > 50 && data.AsSpan().StartsWith("SPIN1"u8))
        {
            try { data = ProtectedData.Unprotect(data[5..], null, DataProtectionScope.CurrentUser); }
            catch (CryptographicException ex) { throw new InvalidDataException(Ui.Text("Повреждена настройка PIN Studio."), ex); }
        }
        if (data.Length == 48) return new PinVerifier(data[..16], data[16..]);
        legacy = data.Length == 50 && data[48] is 4 or 6;
        if ((!legacy && data.Length != 49) || data[^1] > 1)
            throw new InvalidDataException(Ui.Text("Повреждена настройка PIN Studio."));
        return new PinVerifier(data[..16], data[16..48]) { Hello = data[^1] == 1 };
    }

    public void Create(string pin, bool hello)
    {
        using var lease = AcquireLease();
        Save(pin, false, hello);
    }

    private FileStream AcquireLease()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        return new FileStream(path + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
    }

    private int failures;
    private long retryAt;

    public void Confirm(string currentPin)
    {
        using var lease = AcquireLease();
        VerifyCurrent(currentPin);
    }

    private PinVerifier VerifyCurrent(string currentPin)
    {
        if (Environment.TickCount64 < retryAt) throw new InvalidOperationException(Ui.Text("Повторите попытку через минуту."));
        var previous = Read(out _) ?? throw new InvalidOperationException(Ui.Text("PIN Studio не настроен."));
        var hash = Derive(currentPin, previous.Salt);
        try
        {
            if (!CryptographicOperations.FixedTimeEquals(hash, previous.Hash))
            {
                if (++failures >= 5) { retryAt = Environment.TickCount64 + 60_000; failures = 0; }
                throw new InvalidOperationException(Ui.Text("Неверный текущий PIN."));
            }
        }
        finally { CryptographicOperations.ZeroMemory(hash); }
        failures = 0;
        return previous;
    }

    public (PinVerifier Previous, PinVerifier? Current) Update(string currentPin, string? newPin, bool? hello)
    {
        using var lease = AcquireLease();
        var previous = VerifyCurrent(currentPin);
        if (newPin == null) File.Delete(path);
        else Save(newPin, true, hello ?? previous.Hello, newPin == currentPin ? previous.Salt : null);
        return (previous, Read(out _));
    }

    private void Save(string pin, bool replace, bool hello, byte[]? existingSalt = null)
    {
        if (!IsValid(pin))
            throw new InvalidOperationException(Ui.Text("Введите PIN от 4 до 8 цифр."));
        var salt = existingSalt ?? RandomNumberGenerator.GetBytes(16);
        var hash = Derive(pin, salt);
        try { Write(salt, hash, hello, replace); }
        finally { CryptographicOperations.ZeroMemory(hash); }
    }

    private void Write(byte[] salt, byte[] hash, bool hello, bool replace)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        byte[] raw = [..salt, ..hash, (byte)(hello ? 1 : 0)];
        try
        {
            byte[] data = OperatingSystem.IsWindows()
                ? [.."SPIN1"u8, ..ProtectedData.Protect(raw, null, DataProtectionScope.CurrentUser)] : raw;
            AtomicFile.Write(path, data, replace);
        }
        finally { CryptographicOperations.ZeroMemory(raw); }
    }

    public static byte[] Derive(string pin, byte[] salt) =>
        Rfc2898DeriveBytes.Pbkdf2(pin, salt, 120_000, HashAlgorithmName.SHA256, 32);
}
