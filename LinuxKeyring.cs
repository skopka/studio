using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace Skopka.Studio;

// Threads that predate a lazily created process keyring may not possess its keys.
// Keep the keyring on one OS thread for its entire life, including revocation.
// Only keyutils calls run here. Vault operations and callers remain concurrent.
internal static class LinuxKeyring
{
    private const int ThreadKeyring = -1; // KEY_SPEC_THREAD_KEYRING
    private const uint PossessorOnly = 0x3f000000;
    private static readonly BlockingCollection<Action> Requests = new();

    static LinuxKeyring()
    {
        var owner = new Thread(() =>
        {
            foreach (var request in Requests.GetConsumingEnumerable()) request();
        }) { IsBackground = true, Name = "Studio Linux keyring" };
        owner.UnsafeStart();
    }

    private static int Invoke(Func<int> operation)
    {
        var done = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        Requests.Add(() =>
        {
            try { done.SetResult(operation()); }
            catch (Exception ex) { done.SetException(ex); }
            finally { operation = null!; } // Do not retain a caller's buffer while idle.
        });
        return done.Task.GetAwaiter().GetResult();
    }

    internal static int Store(byte[] key) => Invoke(() =>
    {
        // Restrict access before putting any secret in the kernel key.
        var name = "skopka-" + Guid.NewGuid().ToString("N");
        int id = Create(name);
        if (id <= 0) throw new CryptographicException();
        try
        {
            if (keyctl_setperm(id, PossessorOnly) < 0 || keyctl_update(id, key, (nuint)key.Length) < 0)
                throw new CryptographicException();
            return id;
        }
        catch
        {
            RevokeAndUnlink(id);
            throw;
        }
    });

    private static int Create(string name)
    {
        const int quotaExceeded = 122; // EDQUOT on Linux x64 and arm64
        // Kernel GC can lag behind unlink when many sessions close in a burst.
        // Retry only this transient quota error, within a bounded time.
        var placeholder = new byte[1];
        for (int attempt = 0; ; ++attempt)
        {
            int id = add_key("user", name, placeholder, 1, ThreadKeyring);
            if (id >= 0 || Marshal.GetLastPInvokeError() != quotaExceeded || attempt == 6) return id;
            Thread.Sleep(5 << attempt);
        }
    }

    internal static void Read(int id, byte[] destination)
    {
        if (id <= 0) throw new ObjectDisposedException(nameof(SessionKey));
        Invoke(() =>
        {
            if (keyctl_read(id, destination, (nuint)destination.Length) != destination.Length)
                throw new CryptographicException();
            return 0;
        });
    }

    internal static void Remove(int id) => Invoke(() => { RevokeAndUnlink(id); return 0; });

    private static void RevokeAndUnlink(int id)
    {
        // Revocation alone leaves a link consuming the per-user quota until GC.
        keyctl_revoke(id);
        keyctl_unlink(id, ThreadKeyring);
    }

    [DllImport("libkeyutils.so.1", SetLastError = true)] private static extern int add_key(string type, string description, byte[] payload, nuint length, int keyring);
    [DllImport("libkeyutils.so.1")] private static extern nint keyctl_setperm(int key, uint permissions);
    [DllImport("libkeyutils.so.1")] private static extern nint keyctl_update(int key, byte[] payload, nuint length);
    [DllImport("libkeyutils.so.1")] private static extern nint keyctl_read(int key, [Out] byte[] payload, nuint length);
    [DllImport("libkeyutils.so.1")] private static extern nint keyctl_revoke(int key);
    [DllImport("libkeyutils.so.1")] private static extern nint keyctl_unlink(int key, int keyring);
}
