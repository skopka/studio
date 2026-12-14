using Microsoft.Win32.SafeHandles;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace Skopka.Studio;

// Process-scoped key protection for an open or quick-locked vault.
internal sealed class SessionKey : IDisposable
{
    private RSACng? hardwareKey;
    private byte[]? wrapped;
    private LinuxTpm? linuxTpm;
    private MacSecurity? mac;
    private int linuxKey;
    private const int ProcessKeyring = -2;

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static RSACng CreateWindowsSessionKey()
    {
        // CngKey.Create adds a .NET ephemeral marker that some platform providers
        // reject. A null name at the NCrypt layer already makes the key temporary.
        static void Check(int status)
        {
            if (status != 0) throw new CryptographicException(status);
        }

        Check(NCryptOpenStorageProvider(out var provider, CngProvider.MicrosoftPlatformCryptoProvider.Provider, 0));
        using var providerLease = provider;
        Check(NCryptCreatePersistedKey(provider, out var key, "RSA", null, 0, 0));
        using var keyLease = key;
        int usage = (int)CngKeyUsages.Decryption;
        Check(NCryptSetProperty(key, "Key Usage", ref usage, sizeof(int), 0));
        Check(NCryptFinalizeKey(key, 0));

        // Open the existing handle without asking .NET to set the marker again.
        using var handle = CngKey.Open(key, CngKeyHandleOpenOptions.None);
        if (handle.KeySize < 2048 || handle.ExportPolicy != CngExportPolicies.None)
            throw new CryptographicException();
        return new RSACng(handle);
    }

    [DllImport("ncrypt.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern int NCryptOpenStorageProvider(out SafeNCryptProviderHandle provider, string name, int flags);
    [DllImport("ncrypt.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern int NCryptCreatePersistedKey(SafeNCryptProviderHandle provider, out SafeNCryptKeyHandle key,
        string algorithm, string? name, int legacyKeySpec, int flags);
    [DllImport("ncrypt.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern int NCryptSetProperty(SafeNCryptKeyHandle key, string property, ref int value, int size, int flags);
    [DllImport("ncrypt.dll", ExactSpelling = true)]
    private static extern int NCryptFinalizeKey(SafeNCryptKeyHandle key, int flags);

    public static bool HardwareAvailable()
    {
        if (!OperatingSystem.IsWindows() && !OperatingSystem.IsLinux() && !OperatingSystem.IsMacOS()) return false;
        var probe = RandomNumberGenerator.GetBytes(32);
        try
        {
            using var storage = Protect(probe);
            if (storage.hardwareKey == null && storage.linuxTpm == null && storage.mac?.Hardware != true) return false;
            var recovered = storage.Recover();
            try { return CryptographicOperations.FixedTimeEquals(probe, recovered); }
            finally { CryptographicOperations.ZeroMemory(recovered); }
        }
        catch (CryptographicException) { return false; }
    }

    public static SessionKey Protect(byte[] key, bool preferHardware = true)
    {
        var result = new SessionKey();
        try
        {
            if (OperatingSystem.IsWindows())
            {
                if (preferHardware)
                {
                    try
                    {
                        result.hardwareKey = CreateWindowsSessionKey();
                        result.wrapped = result.hardwareKey.Encrypt(key, RSAEncryptionPadding.OaepSHA256);
                        return result;
                    }
                    catch (CryptographicException)
                    {
                        result.hardwareKey?.Dispose();
                        result.hardwareKey = null;
                    }
                }
                result.wrapped = GC.AllocateArray<byte>(key.Length, pinned: true);
                key.CopyTo(result.wrapped, 0);
                if (!CryptProtectMemory(result.wrapped, (uint)key.Length, 0)) throw new CryptographicException();
            }
            else if (OperatingSystem.IsLinux())
            {
                if (preferHardware && File.Exists("/dev/tpmrm0"))
                {
                    try { result.linuxTpm = LinuxTpm.Wrap(LinuxTpm.Device, key, out result.wrapped); }
                    catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException) { }
                    if (result.linuxTpm != null) return result;
                }
                // Restrict access before placing any actual secret in the kernel key.
                result.linuxKey = add_key("user", "skopka-" + Guid.NewGuid().ToString("N"), new byte[1], 1, ProcessKeyring);
                if (result.linuxKey < 0 || keyctl_setperm(result.linuxKey, 0x3f000000) < 0 ||
                    keyctl_update(result.linuxKey, key, (nuint)key.Length) < 0) throw new CryptographicException();
            }
            else if (OperatingSystem.IsMacOS())
                result.mac = MacSecurity.Wrap(key, preferHardware, out result.wrapped);
            else throw new PlatformNotSupportedException();
            return result;
        }
        catch { result.Dispose(); throw; }
    }

    public byte[] Recover()
    {
        if (OperatingSystem.IsWindows() && hardwareKey != null)
            return hardwareKey.Decrypt(wrapped!, RSAEncryptionPadding.OaepSHA256);
        if (linuxTpm != null) return linuxTpm.Recover(wrapped!);
        var key = GC.AllocateArray<byte>(32, pinned: true);
        try
        {
            if (OperatingSystem.IsWindows())
            {
                wrapped!.CopyTo(key, 0);
                if (!CryptUnprotectMemory(key, (uint)key.Length, 0)) throw new CryptographicException();
            }
            else if (mac != null) mac.Recover(wrapped!, key);
            else if (keyctl_read(linuxKey, key, (nuint)key.Length) != key.Length) throw new CryptographicException();
            return key;
        }
        catch { CryptographicOperations.ZeroMemory(key); throw; }
    }

    public void Dispose()
    {
        mac?.Dispose();
        linuxTpm?.Dispose();
        hardwareKey?.Dispose();
        if (wrapped != null) CryptographicOperations.ZeroMemory(wrapped);
        if (linuxKey > 0) { keyctl_revoke(linuxKey); linuxKey = 0; }
    }

    [DllImport("crypt32.dll")] private static extern bool CryptProtectMemory([In, Out] byte[] data, uint length, uint flags);
    [DllImport("crypt32.dll")] private static extern bool CryptUnprotectMemory([In, Out] byte[] data, uint length, uint flags);
    [DllImport("libkeyutils.so.1")] private static extern int add_key(string type, string description, byte[] payload, nuint length, int keyring);
    [DllImport("libkeyutils.so.1")] private static extern nint keyctl_setperm(int key, uint permissions);
    [DllImport("libkeyutils.so.1")] private static extern nint keyctl_update(int key, byte[] payload, nuint length);
    [DllImport("libkeyutils.so.1")] private static extern nint keyctl_read(int key, [Out] byte[] payload, nuint length);
    [DllImport("libkeyutils.so.1")] private static extern nint keyctl_revoke(int key);
}
