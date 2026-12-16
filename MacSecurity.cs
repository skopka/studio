using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Microsoft.Win32.SafeHandles;

namespace Skopka.Studio;

internal sealed class MacSecurity : SafeHandleZeroOrMinusOneIsInvalid
{
    private const string Library = "libstudio-mac.dylib";
    private MacSecurity() : base(true) { }
    public bool Hardware { get; private init; }

    [DllImport(Library)] private static extern nint studio_wrap(int enclave, byte[] key, [Out] byte[] output, ref int length);
    [DllImport(Library)] private static extern int studio_unwrap(MacSecurity key, byte[] input, int length, [Out] byte[] output);
    [DllImport(Library)] private static extern void studio_release(nint key);
    [DllImport(Library)] internal static extern int studio_touch([MarshalAs(UnmanagedType.LPUTF8Str)] string? reason);
    internal delegate void SessionChanged(int locked);
    [DllImport(Library)] internal static extern void studio_watch(SessionChanged? callback);
    [DllImport(Library)] internal static extern int studio_peer(System.Net.Sockets.SafeSocketHandle socket);

    internal static MacSecurity Wrap(byte[] key, bool hardware, out byte[] wrapped)
    {
        if (key.Length != 32) throw new CryptographicException();
        wrapped = new byte[256];
        int length = wrapped.Length;
        var ptr = hardware ? studio_wrap(1, key, wrapped, ref length) : 0;
        var usedEnclave = ptr != 0;
        if (!usedEnclave) ptr = studio_wrap(0, key, wrapped, ref length);
        if (ptr == 0) throw new CryptographicException();
        var result = new MacSecurity { Hardware = usedEnclave };
        result.SetHandle(ptr);
        Array.Resize(ref wrapped, length);
        return result;
    }

    internal void Recover(byte[] wrapped, byte[] key)
    {
        if (key.Length != 32 || studio_unwrap(this, wrapped, wrapped.Length, key) != 1)
            throw new CryptographicException();
    }

    protected override bool ReleaseHandle() { studio_release(handle); return true; }
}
