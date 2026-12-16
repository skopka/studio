using System.Runtime.InteropServices;

namespace Skopka.Studio;

internal static class LinuxSession
{
    private const string Systemd = "libsystemd.so.0";
    [DllImport("libc")] private static extern int prctl(int option, nuint value, nuint arg3, nuint arg4, nuint arg5);
    [DllImport(Systemd)] private static extern int sd_bus_open_system(out nint bus);
    [DllImport(Systemd)] private static extern nint sd_bus_flush_close_unref(nint bus);
    [DllImport(Systemd)] private static extern int sd_bus_get_property_trivial(nint bus, string service,
        string path, string iface, string property, nint error, byte type, out int value);

    public static bool DisableDumps() => prctl(4 /* PR_SET_DUMPABLE */, 0, 0, 0, 0) == 0;

    public static async Task Watch(Action locked, Action unlocked, Action unavailable, CancellationToken stop)
    {
        bool? previous = null;
        bool reportedUnavailable = false;
        while (!stop.IsCancellationRequested)
        {
            bool? state = await Task.Run(ReadLockState);
            if (stop.IsCancellationRequested) return;
            if (state != previous || state == null && !reportedUnavailable)
            {
                if (state == true || (state == null && previous != null)) locked();
                if (state == false && previous != false) unlocked();
                if (state == null) unavailable();
            }
            reportedUnavailable = state == null;
            previous = state;
            try { await Task.Delay(state == null ? 5000 : 1000, stop); }
            catch (OperationCanceledException) { return; }
        }
    }

    private static bool? ReadLockState()
    {
        try
        {
            if (sd_bus_open_system(out var bus) < 0) return null;
            try
            {
                return sd_bus_get_property_trivial(bus, "org.freedesktop.login1", "/org/freedesktop/login1/session/auto",
                    "org.freedesktop.login1.Session", "LockedHint", 0, (byte)'b', out int locked) >= 0 ? locked != 0 : null;
            }
            finally { sd_bus_flush_close_unref(bus); }
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException) { return null; }
    }
}
