using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Microsoft.Win32.SafeHandles;

namespace Skopka.Studio;

internal sealed class LinuxTpm : SafeHandleZeroOrMinusOneIsInvalid
{
    internal const string Device = "device:/dev/tpmrm0";
    private const string Adapter = "skopka-tpm2";
    private LinuxTpm() : base(true) { }

    internal static LinuxTpm? Wrap(string transport, byte[] key, out byte[]? wrapped)
    {
        wrapped = null;
        var modulus = new byte[256];
        var handle = skopka_tpm_open(transport, modulus);
        if (handle.IsInvalid) { handle.Dispose(); return null; }
        try
        {
            using var rsa = RSA.Create(new RSAParameters { Modulus = modulus, Exponent = [1, 0, 1] });
            wrapped = rsa.Encrypt(key, RSAEncryptionPadding.OaepSHA256);
            return handle;
        }
        catch { handle.Dispose(); throw; }
    }

    internal byte[] Recover(byte[] wrapped)
    {
        if (wrapped.Length != 256) throw new CryptographicException();
        var key = GC.AllocateArray<byte>(32, pinned: true);
        if (skopka_tpm_decrypt(this, wrapped, key) != 0) return key;
        CryptographicOperations.ZeroMemory(key);
        throw new CryptographicException();
    }

    protected override bool ReleaseHandle() { skopka_tpm_close(handle); return true; }

    [DllImport(Adapter)] private static extern LinuxTpm skopka_tpm_open(string transport, [Out] byte[] modulus);
    [DllImport(Adapter)] private static extern int skopka_tpm_decrypt(LinuxTpm handle, byte[] wrapped, [Out] byte[] key);
    [DllImport(Adapter)] private static extern void skopka_tpm_close(IntPtr handle);
}
