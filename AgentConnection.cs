using System.Buffers.Binary;
using System.Diagnostics;
using System.IO.Pipes;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace Skopka.Studio;

internal enum AgentMode { Auto, OpenSsh, Bitwarden, Custom }
internal sealed record AgentSelection(AgentMode Mode = AgentMode.Auto, string Path = "");
internal sealed record AgentSnapshot(AgentMode Provider, string Endpoint, bool CanAdd, AgentIdentity[] Keys, int Peer = 0);

internal interface IStudioAgent
{
    Task<AgentSnapshot> List(AgentSelection selection);
    Task Add(AgentSnapshot target, string privateKey);
}

internal sealed class LocalAgent : IStudioAgent
{
    internal const string WindowsPipe = @"\\.\pipe\openssh-ssh-agent";
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
    private static extern nint OpenSCManager(string? machine, string? database, int access);
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
    private static extern nint OpenService(nint manager, string name, int access);
    [DllImport("advapi32.dll")]
    private static extern bool QueryServiceStatusEx(nint service, int level, [Out] int[] status, int length, out int needed);
    [DllImport("advapi32.dll")]
    private static extern bool CloseServiceHandle(nint handle);

    private static bool ServiceOwns(int pid)
    {
        var scm = OpenSCManager(null, null, 1);
        if (scm == 0) return false;
        try
        {
            var service = OpenService(scm, "ssh-agent", 4);
            if (service == 0) return false;
            try
            {
                var status = new int[9]; // SERVICE_STATUS_PROCESS
                return QueryServiceStatusEx(service, 0, status, status.Length * sizeof(int), out _) &&
                    status[1] == 4 && status[7] == pid && pid > 0;
            }
            finally { CloseServiceHandle(service); }
        }
        finally { CloseServiceHandle(scm); }
    }

    internal static IEnumerable<string> Candidates(AgentSelection selection, bool windows, string? socket, string home)
    {
        if (selection.Mode == AgentMode.Custom)
        {
            if (windows ? !selection.Path.StartsWith(@"\\.\pipe\", StringComparison.OrdinalIgnoreCase) || selection.Path.Length <= 9
                : !selection.Path.StartsWith('/'))
                throw new InvalidOperationException(Ui.Text("Укажите полный путь к локальному сокету или каналу."));
            yield return selection.Path;
            yield break;
        }
        if (windows) { yield return WindowsPipe; yield break; }
        if (socket?.StartsWith('/') == true) yield return socket;
        if (selection.Mode != AgentMode.OpenSsh)
        {
            if (OperatingSystem.IsMacOS())
                yield return Path.Combine(home, "Library/Containers/com.bitwarden.desktop/Data/.bitwarden-ssh-agent.sock");
            foreach (var subdirectory in new[] { "", "snap/bitwarden/current", ".var/app/com.bitwarden.desktop/data" })
                yield return Path.Combine(home, subdirectory, ".bitwarden-ssh-agent.sock");
        }
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetNamedPipeServerProcessId(SafePipeHandle handle, out int id);

    [StructLayout(LayoutKind.Sequential)]
    private struct Credentials { internal int Pid; internal uint Uid, Gid; }

    [DllImport("libc", EntryPoint = "getsockopt", SetLastError = true)]
    private static extern int GetPeer(SafeSocketHandle socket, int level, int option, out Credentials peer, ref uint length);

    [DllImport("libc", EntryPoint = "geteuid")]
    private static extern uint EffectiveUser();

    private static AgentMode Identify(int pid, string endpoint)
    {
        try
        {
            using var process = Process.GetProcessById(pid);
            var name = process.ProcessName;
            if (name.Equals("Bitwarden", StringComparison.OrdinalIgnoreCase) ||
                name.Equals("bitwarden-deskt", StringComparison.OrdinalIgnoreCase) ||
                name.Equals("bitwarden-ssh-agent", StringComparison.OrdinalIgnoreCase)) return AgentMode.Bitwarden;
            if (name == "ssh-agent")
            {
#if WINDOWS
                if (OperatingSystem.IsWindows() && endpoint.Equals(WindowsPipe, StringComparison.OrdinalIgnoreCase))
                {
                    if (ServiceOwns(pid)) return AgentMode.OpenSsh;
                }
#endif
                // OpenSSH disables process dumps, so /proc/<pid>/exe may be inaccessible.
                // The Unix connection was checked for the current user's UID before identification.
                if (OperatingSystem.IsLinux())
                {
                    var mode = File.GetUnixFileMode(endpoint);
                    const UnixFileMode shared = UnixFileMode.GroupWrite | UnixFileMode.OtherWrite;
                    if ((mode & shared) == 0 && File.ResolveLinkTarget($"/proc/{pid}/exe", true)?.FullName == "/usr/bin/ssh-agent")
                        return AgentMode.OpenSsh;
                }
            }
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or InvalidOperationException or
            UnauthorizedAccessException or System.ComponentModel.Win32Exception) { }
        return !OperatingSystem.IsWindows() && Path.GetFileName(endpoint) == ".bitwarden-ssh-agent.sock"
            ? AgentMode.Bitwarden : AgentMode.Custom;
    }

    private static async Task<(Stream Connection, AgentMode Provider, int Peer)> Connect(string path, CancellationToken token)
    {
        if (OperatingSystem.IsWindows())
        {
            var pipe = new NamedPipeClientStream(".", path[9..], PipeDirection.InOut, PipeOptions.Asynchronous,
                TokenImpersonationLevel.Identification);
            try
            {
                await pipe.ConnectAsync(750, token);
                return (pipe, GetNamedPipeServerProcessId(pipe.SafePipeHandle, out int pid)
                    ? Identify(pid, path) : AgentMode.Custom, pid);
            }
            catch { pipe.Dispose(); throw; }
        }
        var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        try
        {
            await socket.ConnectAsync(new UnixDomainSocketEndPoint(path), token);
            if (OperatingSystem.IsMacOS())
            {
                var macPeer = MacSecurity.studio_peer(socket.SafeHandle);
                if (macPeer < 0) throw new UnauthorizedAccessException();
                var mode = macPeer > 1 ? AgentMode.OpenSsh :
                    Path.GetFileName(path) == ".bitwarden-ssh-agent.sock" ? AgentMode.Bitwarden : AgentMode.Custom;
                return (new NetworkStream(socket, ownsSocket: true), mode, macPeer);
            }
            uint size = (uint)Marshal.SizeOf<Credentials>();
            // Linux SOL_SOCKET / SO_PEERCRED on the connected local socket.
            var provider = GetPeer(socket.SafeHandle, 1, 17, out var peer, ref size) == 0 && peer.Uid == EffectiveUser()
                ? Identify(peer.Pid, path) : AgentMode.Custom;
            return (new NetworkStream(socket, ownsSocket: true), provider, peer.Pid);
        }
        catch { socket.Dispose(); throw; }
    }

    internal static AgentIdentity[] ParseIdentities(ReadOnlySpan<byte> data)
    {
        static ReadOnlySpan<byte> Field(ref ReadOnlySpan<byte> bytes)
        {
            if (bytes.Length < 4 || BinaryPrimitives.ReadUInt32BigEndian(bytes) > bytes.Length - 4)
                throw new InvalidDataException();
            int size = BinaryPrimitives.ReadInt32BigEndian(bytes);
            var field = bytes.Slice(4, size);
            bytes = bytes[(size + 4)..];
            return field;
        }
        if (data.Length < 5 || data[0] != 12) throw new InvalidDataException();
        uint count = BinaryPrimitives.ReadUInt32BigEndian(data[1..]);
        if (count > 4096) throw new InvalidDataException();
        data = data[5..];
        List<AgentIdentity> keys = [];
        for (int i = 0; i < count; i++)
        {
            var blob = Field(ref data);
            var key = blob;
            var algorithm = Encoding.ASCII.GetString(Field(ref key));
            var comment = Encoding.UTF8.GetString(Field(ref data)).ReplaceLineEndings(" ");
            if (key.IsEmpty || algorithm.Length is 0 or > 128 || algorithm.Any(c => c < '!' || c > '~'))
                throw new InvalidDataException();
            keys.Add(new(algorithm, Convert.ToBase64String(blob), comment));
        }
        if (!data.IsEmpty) throw new InvalidDataException();
        return keys.DistinctBy(k => k.Blob).ToArray();
    }

    public async Task<AgentSnapshot> List(AgentSelection selection)
    {
        var endpoints = Candidates(selection, OperatingSystem.IsWindows(), Environment.GetEnvironmentVariable("SSH_AUTH_SOCK"),
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)).Distinct();
        foreach (var path in endpoints)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            try
            {
                var (connection, provider, peer) = await Connect(path, timeout.Token);
                using var stream = connection;
                if (selection.Mode is AgentMode.OpenSsh or AgentMode.Bitwarden && provider != selection.Mode) continue;
                // RFC 9987: SSH_AGENTC_REQUEST_IDENTITIES is the only request sent to read-only providers.
                await stream.WriteAsync(new byte[] { 0, 0, 0, 1, 11 }, timeout.Token);
                var header = new byte[4];
                await stream.ReadExactlyAsync(header, timeout.Token);
                int length = BinaryPrimitives.ReadInt32BigEndian(header);
                if (length is < 1 or > 4_194_304) throw new InvalidDataException();
                var response = new byte[length];
                await stream.ReadExactlyAsync(response, timeout.Token);
                return new(provider, path, provider == AgentMode.OpenSsh && selection.Mode != AgentMode.Custom && peer > 0,
                    ParseIdentities(response), peer);
            }
            catch (Exception ex) when (ex is IOException or SocketException or UnauthorizedAccessException or TimeoutException
                or OperationCanceledException or ArgumentException or InvalidDataException) { }
        }
        throw new InvalidOperationException(Ui.Text(selection.Mode switch
        {
            AgentMode.Bitwarden => "Откройте Bitwarden Desktop и включите SSH-агент в настройках.",
            AgentMode.Custom => "Не удалось получить ключи. Проверьте путь к агенту и разрешения.",
            AgentMode.OpenSsh when OperatingSystem.IsWindows() => "Включите и запустите службу Windows «OpenSSH Authentication Agent» (ssh-agent) в services.msc. Если службы нет, установите клиент OpenSSH.",
            AgentMode.OpenSsh => "Запустите OpenSSH и проверьте SSH_AUTH_SOCK.",
            _ when OperatingSystem.IsWindows() => "Агент недоступен. Включите SSH-агент в Bitwarden Desktop или запустите службу Windows OpenSSH Authentication Agent.",
            _ => "Агент недоступен. Проверьте SSH_AUTH_SOCK или включите SSH-агент в Bitwarden Desktop."
        }));
    }

    public async Task Add(AgentSnapshot target, string privateKey)
    {
        if (!target.CanAdd || target.Provider != AgentMode.OpenSsh ||
            OperatingSystem.IsWindows() && target.Endpoint != WindowsPipe) throw new InvalidOperationException(Ui.Text("Агент доступен только для чтения."));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var (connection, provider, peer) = await Connect(target.Endpoint, timeout.Token);
        using var stream = connection;
        await SendIdentity(stream, target, provider, peer, privateKey, timeout.Token);
    }

    internal static async Task SendIdentity(Stream stream, AgentSnapshot target, AgentMode provider, int peer,
        string privateKey, CancellationToken token)
    {
        if (!target.CanAdd || provider != AgentMode.OpenSsh || target.Provider != provider || peer <= 0 || target.Peer != peer)
            throw new InvalidOperationException(Ui.Text("Агент изменился. Обновите список и повторите выбор."));
        var packet = IdentityPacket(privateKey);
        try { await stream.WriteAsync(packet, token); }
        finally { System.Security.Cryptography.CryptographicOperations.ZeroMemory(packet); }
        byte[] response = new byte[5];
        await stream.ReadExactlyAsync(response, token);
        if (!response.AsSpan().SequenceEqual(new byte[] { 0, 0, 0, 1, 6 }))
            throw new InvalidOperationException(Ui.Text("Не удалось выполнить операцию. Проверьте службу ssh-agent и обновите список."));
    }

    // The unencrypted OpenSSH private block uses RFC 9987 field order.
    // Send only the typed key fields and comment, without check integers or padding.
    internal static byte[] IdentityPacket(string pem)
    {
        static ReadOnlySpan<byte> Field(ref ReadOnlySpan<byte> bytes)
        {
            if (bytes.Length < 4 || BinaryPrimitives.ReadUInt32BigEndian(bytes) > bytes.Length - 4)
                throw new InvalidDataException();
            var size = BinaryPrimitives.ReadInt32BigEndian(bytes);
            var value = bytes.Slice(4, size);
            bytes = bytes[(4 + size)..];
            return value;
        }
        Microsoft.DevTunnels.Ssh.Keys.KeyData key;
        if (pem.StartsWith("-----BEGIN OPENSSH PRIVATE KEY-----", StringComparison.Ordinal))
        {
            if (!Microsoft.DevTunnels.Ssh.Keys.KeyData.TryDecodePem(pem, out key)) throw new InvalidDataException();
        }
        else
        {
            using var pair = Microsoft.DevTunnels.Ssh.KeyPair.ImportKey(pem);
            key = new Microsoft.DevTunnels.Ssh.Keys.OpenSshKeyFormatter().Export(pair, true);
        }
        try
        {
            ReadOnlySpan<byte> data = key.Data;
            if (!data.StartsWith("openssh-key-v1\0"u8)) throw new InvalidDataException();
            data = data[15..];
            if (!Field(ref data).SequenceEqual("none"u8) || !Field(ref data).SequenceEqual("none"u8) ||
                !Field(ref data).IsEmpty || BinaryPrimitives.ReadInt32BigEndian(data) != 1) throw new InvalidDataException();
            data = data[4..];
            Field(ref data);
            var body = Field(ref data)[8..];
            var remaining = body;
            int fields = Encoding.ASCII.GetString(Field(ref remaining)) switch
            {
                "ssh-ed25519" => 3, "ssh-rsa" => 7,
                "ecdsa-sha2-nistp256" or "ecdsa-sha2-nistp384" or "ecdsa-sha2-nistp521" => 4,
                _ => throw new InvalidDataException()
            };
            for (int i = 0; i < fields; i++) Field(ref remaining);
            int size = body.Length - remaining.Length;
            var packet = new byte[size + 5];
            BinaryPrimitives.WriteInt32BigEndian(packet, size + 1);
            packet[4] = 17;
            body[..size].CopyTo(packet.AsSpan(5));
            return packet;
        }
        finally { System.Security.Cryptography.CryptographicOperations.ZeroMemory(key.Data); }
    }
}
