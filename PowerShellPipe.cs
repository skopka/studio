#if WINDOWS
using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text.Json;
using Avalonia.Threading;
using Microsoft.Win32.SafeHandles;

namespace Skopka.Studio;

internal sealed record PasswordRequest(Guid Session, Guid? Id, string? Project, string? Name, bool Credential)
{
    internal bool Valid => Session != Guid.Empty && (Id.HasValue
        ? Id != Guid.Empty && Project == null && Name == null
        : !string.IsNullOrWhiteSpace(Project) && !string.IsNullOrWhiteSpace(Name));
}

internal sealed record PowerShellPeer(int Pid, long Started, string Image);
internal sealed record PasswordGrant(PowerShellPeer Peer, Guid Session, Guid Scope, Guid Entry, DateTimeOffset? Updated, bool Credential);

internal sealed class PasswordGrants
{
    internal const long Lifetime = 2 * 60 * 60 * 1000;
    private readonly Dictionary<PasswordGrant, long> expires = [];

    internal bool Allows(PasswordGrant key, long now) => expires.TryGetValue(key, out var end) && now < end;

    internal void Allow(PasswordGrant key, long now)
    {
        foreach (var old in expires.Where(pair => pair.Value <= now).Select(pair => pair.Key).ToArray())
            expires.Remove(old);
        if (expires.Count >= 256) expires.Clear();
        expires[key] = now + Lifetime;
    }

    internal void Clear() => expires.Clear();
}

// One local request per connection. Only the UI thread can authorize or touch the vault.
internal sealed class PowerShellPipe : IDisposable
{
    internal const int Denied = -1, Ambiguous = -2;
    private readonly CancellationTokenSource stop = new();
    private readonly NamedPipeServerStream pipe;
    private readonly Func<PowerShellPeer, PasswordRequest, CancellationToken, Task<byte[]?>> request;
    private readonly bool elevated;
    private readonly SecurityIdentifier user;
    private readonly int session;

    internal PowerShellPipe(Func<PowerShellPeer, PasswordRequest, CancellationToken, Task<byte[]?>> request)
    {
        this.request = request;
        using var self = Process.GetCurrentProcess();
        session = self.SessionId;
        using var identity = WindowsIdentity.GetCurrent();
        elevated = IsAdmin(identity);
        user = identity.User!;
        var acl = new PipeSecurity();
        acl.SetAccessRuleProtection(true, false);
        acl.AddAccessRule(new(new SecurityIdentifier(WellKnownSidType.NetworkSid, null),
            PipeAccessRights.FullControl, AccessControlType.Deny));
        acl.AddAccessRule(new(user, PipeAccessRights.FullControl, AccessControlType.Allow));
        pipe = NamedPipeServerStreamAcl.Create($"Skopka.Studio.password.v1.{self.Id}", PipeDirection.InOut, 1,
            PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.FirstPipeInstance, 8192, 8192, acl);
        _ = Task.Run(Listen);
    }

    private static bool IsAdmin(WindowsIdentity identity) =>
        new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetNamedPipeClientProcessId(SafePipeHandle pipe, out int pid);

    private bool SameUser()
    {
        bool valid = false;
        pipe.RunAsClient(() =>
        {
            using var caller = WindowsIdentity.GetCurrent(true);
            valid = caller?.User != null && user.Equals(caller.User) && IsAdmin(caller) == elevated;
        });
        return valid;
    }

    private async Task Listen()
    {
        while (!stop.IsCancellationRequested)
        {
            try
            {
                await pipe.WaitForConnectionAsync(stop.Token);
                await Serve();
            }
            catch (Exception) when (!stop.IsCancellationRequested)
            {
                // Invalid, disconnected or unresponsive client. Never log the payload.
                await Task.Delay(150);
            }
            catch (Exception) when (stop.IsCancellationRequested) { return; }
            finally
            {
                try { if (pipe.IsConnected) pipe.Disconnect(); }
                catch (Exception ex) when (ex is IOException or InvalidOperationException) { }
            }
        }
    }

    private async Task Serve()
    {
        if (!GetNamedPipeClientProcessId(pipe.SafePipeHandle, out int pid)) return;
        using var process = Process.GetProcessById(pid);
        _ = process.Handle; // Keep a handle to this specific process until the reply.
        if (process.SessionId != session || process.ProcessName.ToLowerInvariant() is not ("pwsh" or "powershell")) return;
        var peer = new PowerShellPeer(pid, process.StartTime.ToUniversalTime().Ticks, process.MainModule!.FileName);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        var token = timeout.Token;
        var length = new byte[4];
        await pipe.ReadExactlyAsync(length, token);
        int size = BitConverter.ToInt32(length);
        if (size is < 2 or > 8192 || !SameUser()) return;
        var data = new byte[size];
        await pipe.ReadExactlyAsync(data, token);
        if (JsonSerializer.Deserialize<PasswordRequest>(data) is not { Valid: true } query) return;
        timeout.CancelAfter(TimeSpan.FromMinutes(2));
        var watcher = WatchDisconnect(timeout);
        try
        {
            await Dispatcher.UIThread.InvokeAsync(async () =>
            {
                if (process.HasExited || token.IsCancellationRequested) return;
                var reply = await request(peer, query, token);
                try
                {
                    if (process.HasExited || token.IsCancellationRequested) return;
                    timeout.CancelAfter(TimeSpan.FromSeconds(5));
                    // Start delivery on the UI thread, before another lock event can run.
                    await pipe.WriteAsync(reply ?? BitConverter.GetBytes(Denied), token);
                }
                finally
                {
                    if (reply != null) CryptographicOperations.ZeroMemory(reply);
                }
            });
            await watcher; // Disconnecting early would discard unread bytes.
        }
        finally
        {
            timeout.Cancel();
            await watcher;
        }
    }

    private async Task WatchDisconnect(CancellationTokenSource timeout)
    {
        try { _ = await pipe.ReadAsync(new byte[1], timeout.Token); }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException) { }
        finally { timeout.Cancel(); }
    }

    public void Dispose()
    {
        stop.Cancel();
        pipe.Dispose();
    }
}
#endif
