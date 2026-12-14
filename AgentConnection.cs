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
internal sealed record AgentSnapshot(AgentMode Provider, string Endpoint, bool CanAdd, AgentIdentity[] Keys);

internal interface IStudioAgent
{
    Task<AgentSnapshot> List(AgentSelection selection);
    Task Add(AgentSnapshot target, string privateKey);
}

internal sealed class LocalAgent : IStudioAgent
{
    internal const string WindowsPipe = @"\\.\pipe\openssh-ssh-agent";
    private static string Tool => OperatingSystem.IsWindows()
        ? Path.Combine(Environment.SystemDirectory, "OpenSSH", "ssh-add.exe") : "/usr/bin/ssh-add";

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
                    using var service = new System.ServiceProcess.ServiceController("ssh-agent");
                    if (service.Status == System.ServiceProcess.ServiceControllerStatus.Running) return AgentMode.OpenSsh;
                }
#endif
                // OpenSSH disables process dumps, so /proc/<pid>/exe may be inaccessible.
                // The Unix connection was checked for the current user's UID before identification.
                if (OperatingSystem.IsLinux())
                {
                    var mode = File.GetUnixFileMode(endpoint);
                    const UnixFileMode shared = UnixFileMode.GroupWrite | UnixFileMode.OtherWrite;
                    if ((mode & shared) == 0) return AgentMode.OpenSsh;
                }
            }
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or InvalidOperationException or
            UnauthorizedAccessException or System.ComponentModel.Win32Exception) { }
        return !OperatingSystem.IsWindows() && Path.GetFileName(endpoint) == ".bitwarden-ssh-agent.sock"
            ? AgentMode.Bitwarden : AgentMode.Custom;
    }

    private static async Task<(Stream Connection, AgentMode Provider)> Connect(string path, CancellationToken token)
    {
        if (OperatingSystem.IsWindows())
        {
            var pipe = new NamedPipeClientStream(".", path[9..], PipeDirection.InOut, PipeOptions.Asynchronous,
                TokenImpersonationLevel.Identification);
            try
            {
                await pipe.ConnectAsync(750, token);
                return (pipe, GetNamedPipeServerProcessId(pipe.SafePipeHandle, out int pid)
                    ? Identify(pid, path) : AgentMode.Custom);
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
                var mode = macPeer == 1 ? AgentMode.OpenSsh :
                    Path.GetFileName(path) == ".bitwarden-ssh-agent.sock" ? AgentMode.Bitwarden : AgentMode.Custom;
                return (new NetworkStream(socket, ownsSocket: true), mode);
            }
            uint size = (uint)Marshal.SizeOf<Credentials>();
            // Linux SOL_SOCKET / SO_PEERCRED on the connected local socket.
            var provider = GetPeer(socket.SafeHandle, 1, 17, out var peer, ref size) == 0 && peer.Uid == EffectiveUser()
                ? Identify(peer.Pid, path) : AgentMode.Custom;
            return (new NetworkStream(socket, ownsSocket: true), provider);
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
                var (connection, provider) = await Connect(path, timeout.Token);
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
                return new(provider, path, provider == AgentMode.OpenSsh && selection.Mode != AgentMode.Custom && File.Exists(Tool),
                    ParseIdentities(response));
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
        var start = new ProcessStartInfo(Tool)
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true,
            StandardInputEncoding = new UTF8Encoding(false), RedirectStandardOutput = true, RedirectStandardError = true,
            WorkingDirectory = Path.GetDirectoryName(Tool)!, ArgumentList = { "-" }
        };
        if (OperatingSystem.IsWindows()) start.Environment.Remove("SSH_AUTH_SOCK");
        else start.Environment["SSH_AUTH_SOCK"] = target.Endpoint;
        start.Environment.Remove("SSH_ASKPASS");
        start.Environment["SSH_ASKPASS_REQUIRE"] = "never";
        using var process = Process.Start(start) ?? throw new IOException();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        try
        {
            var output = process.StandardOutput.ReadToEndAsync(timeout.Token);
            var errors = process.StandardError.ReadToEndAsync(timeout.Token);
            await process.StandardInput.WriteAsync((privateKey.TrimEnd('\r', '\n') + "\n").AsMemory(), timeout.Token);
            process.StandardInput.Close();
            await process.WaitForExitAsync(timeout.Token);
            await Task.WhenAll(output, errors);
            if (process.ExitCode != 0) throw new InvalidOperationException(Ui.Text("Не удалось выполнить операцию. Проверьте службу ssh-agent и обновите список."));
        }
        finally { if (!process.HasExited) process.Kill(); }
    }
}
