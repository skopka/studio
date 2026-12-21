using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Threading;
using System.Runtime.InteropServices;

namespace Skopka.Studio;

internal sealed class SecureClipboard
{
    private readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromSeconds(30) };
    private IClipboard? clipboard;
    private WeakReference<DataTransfer>? transfer;
    private uint sequence;
    private int generation;
    internal event Action? Changed;

    internal async Task<string?> OwnedText()
    {
        int ticket = generation;
        if (clipboard is not { } target || transfer == null || !transfer.TryGetTarget(out var data)) return null;
        var current = await target.TryGetInProcessDataAsync();
        return ticket == generation && Owns(data, current, sequence, OperatingSystem.IsWindows() ? GetClipboardSequenceNumber() : 0)
            ? data.TryGetText() : null;
    }

    [DllImport("user32.dll")] private static extern uint GetClipboardSequenceNumber();
    [DllImport("user32.dll")] private static extern bool OpenClipboard(nint owner);
    [DllImport("user32.dll")] private static extern bool CloseClipboard();
    [DllImport("user32.dll")] private static extern bool EmptyClipboard();

    internal static DataTransfer Create(string text, bool windows)
    {
        var item = DataTransferItem.CreateText(text);
        if (windows)
        {
            item.Set(DataFormat.CreateBytesPlatformFormat("ExcludeClipboardContentFromMonitorProcessing"), new byte[4]);
            item.Set(DataFormat.CreateBytesPlatformFormat("CanUploadToCloudClipboard"), new byte[4]);
            item.Set(DataFormat.CreateBytesPlatformFormat("CanIncludeInClipboardHistory"), new byte[4]);
        }
        var data = new DataTransfer();
        data.Add(item);
        return data;
    }

    internal SecureClipboard() => timer.Tick += (_, _) => Clear();

    internal async Task Copy(IClipboard target, string value)
    {
        int ticket = ++generation;
        Changed?.Invoke();
        var data = Create(value, OperatingSystem.IsWindows());
        await target.SetDataAsync(data);
        if (ticket != generation)
        {
            if (ReferenceEquals(data, await target.TryGetInProcessDataAsync())) await target.ClearAsync();
            return;
        }
        clipboard = target;
        transfer = new(data);
        sequence = OperatingSystem.IsWindows() ? GetClipboardSequenceNumber() : 0;
        timer.Stop();
        timer.Start();
    }

    internal static bool Owns(object? expected, object? current, uint original, uint now) =>
        expected != null && ReferenceEquals(expected, current) && original == now;

    internal async void Clear()
    {
        timer.Stop();
        int ticket = ++generation;
        Changed?.Invoke();
        var target = clipboard;
        clipboard = null;
        if (target == null || transfer == null || !transfer.TryGetTarget(out var data)) return;
        try
        {
            var current = await target.TryGetInProcessDataAsync();
            if (ticket != generation || !Owns(data, current, sequence, OperatingSystem.IsWindows() ? GetClipboardSequenceNumber() : 0)) return;
            if (!OperatingSystem.IsWindows()) { await target.ClearAsync(); return; }
            // Recheck the sequence while holding the system clipboard lock.
            for (int attempt = 0; attempt < 5 && ticket == generation; attempt++)
            {
                if (OpenClipboard(0))
                {
                    try { if (sequence == GetClipboardSequenceNumber()) EmptyClipboard(); }
                    finally { CloseClipboard(); }
                    return;
                }
                await Task.Delay(50);
            }
        }
        catch (Exception) { /* Clipboard may have disappeared during session shutdown. */ }
    }
}

internal sealed partial class StudioWindow
{
    private readonly SecureClipboard secureClipboard = new();
}
