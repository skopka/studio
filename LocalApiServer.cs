using System.Diagnostics;
using System.Net.Sockets;
#if WINDOWS
using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;
#endif
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using Avalonia.Threading;

namespace Skopka.Studio;

internal enum ApiField { Invalid, Password, Credential, Token, PublicKey, PrivateKey, Sops, Browser }
internal enum ApiPermission { Passwords, PublicKeys, PrivateKeys, Sops }

// A separate selector prevents older servers from interpreting new requests as password requests.
[System.Text.Json.Serialization.JsonUnmappedMemberHandling(System.Text.Json.Serialization.JsonUnmappedMemberHandling.Disallow)]
internal sealed record ApiTarget(string Kind, Guid? Id = null, string? Project = null,
    string? Name = null, string? File = null, string? Path = null, string? Origin = null, bool? Automatic = null,
    Guid? Ticket = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    BrowserSave? Entry = null);

[System.Text.Json.Serialization.JsonUnmappedMemberHandling(System.Text.Json.Serialization.JsonUnmappedMemberHandling.Disallow)]
internal sealed record PasswordRequest(Guid Session, Guid? Id, string? Project, string? Name, bool Credential, ApiTarget? Target = null)
{
    internal ApiField Field => Target switch
    {
        null => Credential ? ApiField.Credential : ApiField.Password,
        { Kind: "token" } => ApiField.Token,
        { Kind: "publicKey" } => ApiField.PublicKey,
        { Kind: "privateKey" } => ApiField.PrivateKey,
        { Kind: "sops" } => ApiField.Sops,
        { Kind: "browser" or "browserAccounts" or "browserSelect" or "browserStatus" or "browserSave" } => ApiField.Browser,
        _ => ApiField.Invalid
    };

    internal static ApiPermission Permission(ApiField field) => field switch
    {
        ApiField.Password or ApiField.Credential or ApiField.Token or ApiField.Browser => ApiPermission.Passwords,
        ApiField.PublicKey => ApiPermission.PublicKeys,
        ApiField.PrivateKey => ApiPermission.PrivateKeys,
        ApiField.Sops => ApiPermission.Sops,
        _ => throw new ArgumentOutOfRangeException(nameof(field))
    };

    internal bool Valid
    {
        get
        {
            static bool Text(string? s) => !string.IsNullOrWhiteSpace(s) && !s.Any(char.IsControl);
            static bool Selector(Guid? id, string? project, string? name) => id.HasValue
                ? id != Guid.Empty && project == null && name == null
                : Text(project) && Text(name);
            if (Session == Guid.Empty || Field == ApiField.Invalid) return false;
            if (Target == null) return Selector(Id, Project, Name);
            if (Id != null || Project != null || Name != null || Credential) return false;
            if (Target.Entry != null && Target.Kind != "browserSave") return false;
            if (Target.Kind == "browserStatus")
                return Target is { Automatic: false, Origin: null, Id: null, Ticket: null, Project: null, Name: null, File: null, Path: null };
            if (Field == ApiField.Browser)
                return Target is { Project: null, Name: null, File: null, Path: null } &&
                    BrowserSite.IsOrigin(Target.Origin) && Target switch
                    {
                        { Kind: "browserSelect", Automatic: not null, Id: Guid id, Ticket: Guid ticket } =>
                            id != Guid.Empty && ticket != Guid.Empty,
                        { Kind: "browserAccounts", Automatic: not null, Id: null, Ticket: null } => true,
                        { Kind: "browserSave", Automatic: false, Id: null, Ticket: null, Entry.Valid: true } => true,
                        { Kind: "browser", Id: null, Ticket: null } => true,
                        _ => false
                    };
            if (Target.Origin != null || Target.Automatic != null || Target.Ticket != null) return false;
            if (Field == ApiField.Sops)
                return Target.Name == null && Text(Target.Path) && Selector(Target.Id, Target.Project, Target.File);
            return Target.File == null && Target.Path == null && Selector(Target.Id, Target.Project, Target.Name);
        }
    }
}

internal sealed record LocalApiPeer(int Pid, long Started, string Image);
// An API client can recreate its Session within the same OS process.
// Never use the caller-supplied session UUID to identify a process or a project.
internal sealed record ApiGrant(LocalApiPeer Peer, Guid Vault, Guid Project, Guid? UnassignedEntry = null);

// Positive values are minutes. Only Studio's consent dialog selects this value.
internal enum ApiDuration { Once = 0, Minutes15 = 15, Hour = 60, Hours2 = 120, Hours4 = 240, Hours8 = 480, Session = -1 }

internal sealed class ApiGrants
{
    private readonly Dictionary<ApiGrant, (long End, HashSet<ApiPermission> Categories)> active = [];

    internal bool Allows(ApiGrant key, ApiPermission category, long now) =>
        category != ApiPermission.PrivateKeys && active.TryGetValue(key, out var grant) &&
        now < grant.End && grant.Categories.Contains(category);

    internal void Allow(ApiGrant key, IEnumerable<ApiPermission> categories, ApiDuration duration, long now)
    {
        if (duration == ApiDuration.Once || !Enum.IsDefined(duration)) return;
        var end = duration == ApiDuration.Session ? long.MaxValue : now + (long)duration * 60_000;
        if (key.Project == Guid.Empty && key.UnassignedEntry == null) return;
        var allowed = categories.Where(p => p != ApiPermission.PrivateKeys).ToHashSet();
        if (allowed.Count == 0) return;
        foreach (var old in active.Where(pair => pair.Value.End <= now).Select(pair => pair.Key).ToArray())
            active.Remove(old);
        if (active.Count >= 256) active.Clear();
        active[key] = (end, allowed);
    }

    internal void Revoke(ApiPermission permission)
    {
        foreach (var grant in active.Values) grant.Categories.Remove(permission);
    }

    internal void Clear() => active.Clear();
}

// One local request per connection. Only the UI thread can authorize or touch the vault.
internal sealed class LocalApiServer : IDisposable
{
    internal const int Denied = -1, Ambiguous = -2;
    private readonly CancellationTokenSource stop = new();
    private readonly Func<LocalApiPeer, PasswordRequest, CancellationToken, Task<byte[]?>> request;
#if WINDOWS
    private readonly NamedPipeServerStream pipe;
    private readonly bool elevated;
    private readonly SecurityIdentifier user;
    private readonly int session;
#else
    private readonly Socket listener;
    private readonly string directory;
#endif
    private string Endpoint { get; }

    internal LocalApiServer(Func<LocalApiPeer, PasswordRequest, CancellationToken, Task<byte[]?>> request)
    {
        this.request = request;
#if WINDOWS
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
        Endpoint = $"Skopka.Studio.password.v1.{self.Id}";
        pipe = NamedPipeServerStreamAcl.Create(Endpoint, PipeDirection.InOut, 1,
            PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.FirstPipeInstance, 8192, 8192, acl);
#else
        if (!OperatingSystem.IsLinux() && !OperatingSystem.IsMacOS()) throw new PlatformNotSupportedException();
        // mkdir must create a new private directory. Never reuse an existing path or change its permissions.
        directory = $"/tmp/skopka-studio-{geteuid()}-{Environment.ProcessId}-{Guid.NewGuid():N}";
        Endpoint = Path.Combine(directory, "api.sock");
        listener = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        if (mkdir(directory, 0x1C0) != 0) // 0700
        {
            listener.Dispose();
            throw new IOException();
        }
        try
        {
            listener.Bind(new UnixDomainSocketEndPoint(Endpoint));
            listener.Listen(8);
        }
        catch { Dispose(); throw; }
#endif
        _ = Task.Run(Listen);
    }

#if WINDOWS
    private static bool IsAdmin(WindowsIdentity identity) =>
        new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetNamedPipeClientProcessId(SafePipeHandle pipe, out int pid);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool DisconnectNamedPipe(SafePipeHandle pipe);

    internal static async Task WaitForClient(NamedPipeServerStream server, CancellationToken token)
    {
        const int noData = unchecked((int)0x800700E8); // HRESULT_FROM_WIN32(ERROR_NO_DATA)
        while (true)
        {
            try
            {
                await server.WaitForConnectionAsync(token);
                return;
            }
            catch (IOException ex) when (ex.HResult == noData && !token.IsCancellationRequested)
            {
                // A client opened and closed the pipe before ConnectNamedPipe.
                // .NET still considers it waiting, so managed Disconnect cannot run.
                if (!DisconnectNamedPipe(server.SafePipeHandle)) throw;
            }
        }
    }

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

#else
    [DllImport("/usr/lib/libproc.dylib")]
    private static extern int proc_pidpath(int pid, [Out] byte[] path, uint size);

    private static string? UnixImage(int pid)
    {
        if (OperatingSystem.IsLinux()) return new FileInfo($"/proc/{pid}/exe").LinkTarget;
        var path = new byte[4096];
        int length = proc_pidpath(pid, path, (uint)path.Length);
        return length > 0 ? System.Text.Encoding.UTF8.GetString(path, 0, length).TrimEnd('\0') : null;
    }

    [DllImport("libc")] private static extern uint geteuid();
    [DllImport("libc")] private static extern int mkdir(string path, uint mode);
    [DllImport("libc")] private static extern int getpeereid(SafeSocketHandle socket, out uint uid, out uint gid);
    [StructLayout(LayoutKind.Sequential)]
    private struct Credentials { internal int Pid; internal uint Uid, Gid; }
    [DllImport("libc")]
    private static extern int getsockopt(SafeSocketHandle socket, int level, int option, out Credentials peer, ref uint length);

    private static int PeerPid(Socket socket)
    {
        if (OperatingSystem.IsMacOS())
        {
            uint len = sizeof(int);
            // SOL_LOCAL / LOCAL_PEERPID returns only a pid_t.
            return getpeereid(socket.SafeHandle, out var uid, out _) == 0 && uid == geteuid() &&
                getsockopt(socket.SafeHandle, 0, 2, out var pid, ref len) == 0 && len == sizeof(int) ? pid.Pid : -1;
        }
        uint size = (uint)Marshal.SizeOf<Credentials>();
        // Linux SOL_SOCKET / SO_PEERCRED.
        return getsockopt(socket.SafeHandle, 1, 17, out var peer, ref size) == 0 &&
            size == Marshal.SizeOf<Credentials>() && peer.Uid == geteuid() ? peer.Pid : -1;
    }
#endif

    private async Task Listen()
    {
        while (!stop.IsCancellationRequested)
        {
            try
            {
#if WINDOWS
                await WaitForClient(pipe, stop.Token);
                try
                {
                    if (GetNamedPipeClientProcessId(pipe.SafePipeHandle, out int pid)) await Serve(pipe, pid);
                }
                finally
                {
                    // EOF may mark a stream Broken (IsConnected == false). The native
                    // instance still needs disconnecting before accepting another client.
                    if (!stop.IsCancellationRequested) pipe.Disconnect();
                }
#else
                using var socket = await listener.AcceptAsync(stop.Token);
                using var stream = new NetworkStream(socket);
                await Serve(stream, PeerPid(socket));
#endif
            }
            catch (Exception) when (!stop.IsCancellationRequested)
            {
                // Invalid, disconnected or unresponsive client. Never log the payload.
                await Task.Delay(150);
            }
            catch (Exception) when (stop.IsCancellationRequested) { return; }
        }
    }

    private async Task Serve(Stream stream, int pid)
    {
        if (pid <= 0) return;
        using var process = Process.GetProcessById(pid);
#if WINDOWS
        _ = process.Handle;
        if (process.SessionId != session) return;
#endif
        var peer = Identify(process);
        bool Connected()
        {
            if (process.HasExited) return false;
            using var current = Process.GetProcessById(pid);
            return peer == Identify(current);
        }
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
        timeout.CancelAfter(TimeSpan.FromSeconds(5));
        var token = timeout.Token;
        var length = new byte[4];
        await stream.ReadExactlyAsync(length, token);
        int size = BitConverter.ToInt32(length);
        if (size is < 2 or > 8192) return;
#if WINDOWS
        if (!SameUser()) return;
#endif
        var data = new byte[size];
        PasswordRequest? query;
        try
        {
            await stream.ReadExactlyAsync(data, token);
            query = JsonSerializer.Deserialize<PasswordRequest>(data);
        }
        finally { CryptographicOperations.ZeroMemory(data); }
        if (query is not { Valid: true }) return;
        timeout.CancelAfter(TimeSpan.FromMinutes(2));
        var watcher = WatchDisconnect(stream, timeout);
        try
        {
            await Dispatcher.UIThread.InvokeAsync(async () =>
            {
                if (token.IsCancellationRequested || !Connected()) return;
                var reply = await request(peer, query, token);
                try
                {
                    if (token.IsCancellationRequested || !Connected()) return;
                    timeout.CancelAfter(TimeSpan.FromSeconds(5));
                    // Start delivery on the UI thread, before another lock event can run.
                    await stream.WriteAsync(reply ?? BitConverter.GetBytes(Denied), token);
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

    private static LocalApiPeer Identify(Process process)
    {
        var started = process.StartTime.ToUniversalTime().Ticks;
#if WINDOWS
        var image = process.MainModule?.FileName;
#else
        var image = UnixImage(process.Id);
#endif
        if (string.IsNullOrEmpty(image) || !Path.IsPathFullyQualified(image) ||
            image.Any(c => char.IsControl(c) || char.GetUnicodeCategory(c) == System.Globalization.UnicodeCategory.Format))
            throw new UnauthorizedAccessException();
        return new LocalApiPeer(process.Id, started, image);
    }

    private static async Task WatchDisconnect(Stream stream, CancellationTokenSource timeout)
    {
        try { _ = await stream.ReadAsync(new byte[1], timeout.Token); }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException) { }
        finally { timeout.Cancel(); }
    }

    public void Dispose()
    {
        if (stop.IsCancellationRequested) return;
        stop.Cancel();
#if WINDOWS
        pipe.Dispose();
#else
        listener.Dispose();
        try { File.Delete(Endpoint); Directory.Delete(directory); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
#endif
    }
}
