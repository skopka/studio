using System.Security.Cryptography;

namespace Skopka.Studio;

internal sealed class StudioPin(string path)
{
    public bool Exists => File.Exists(path);

    public PinVerifier? Read()
    {
        if (!Exists) return null;
        var data = File.ReadAllBytes(path);
        if (data.Length == 48) return new PinVerifier(data[..16], data[16..]);
        bool legacy = data.Length == 50 && data[48] is 4 or 6;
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

    public (PinVerifier Previous, PinVerifier? Current) Update(string currentPin, string? newPin, bool? hello)
    {
        using var lease = AcquireLease();
        if (Environment.TickCount64 < retryAt) throw new InvalidOperationException(Ui.Text("Повторите попытку через минуту."));
        var previous = Read() ?? throw new InvalidOperationException(Ui.Text("PIN Studio не настроен."));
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
        if (newPin == null) File.Delete(path);
        else Save(newPin, true, hello ?? previous.Hello, newPin == currentPin ? previous.Salt : null);
        return (previous, Read());
    }

    private void Save(string pin, bool replace, bool hello, byte[]? existingSalt = null)
    {
        if (pin.Length is not (4 or 6) || !pin.All(char.IsAsciiDigit))
            throw new InvalidOperationException(Ui.Text("Введите PIN из 4 или 6 цифр."));
        var salt = existingSalt ?? RandomNumberGenerator.GetBytes(16);
        var hash = Derive(pin, salt);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temp = path + "." + Guid.NewGuid().ToString("N");
        try
        {
            var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
            if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            using (var file = new FileStream(temp, options))
            {
                file.Write(salt); file.Write(hash);
                file.WriteByte((byte)(hello ? 1 : 0));
                file.Flush(true);
            }
            File.Move(temp, path, replace);
        }
        finally { CryptographicOperations.ZeroMemory(hash); File.Delete(temp); }
    }

    public static byte[] Derive(string pin, byte[] salt) =>
        Rfc2898DeriveBytes.Pbkdf2(pin, salt, 120_000, HashAlgorithmName.SHA256, 32);
}
