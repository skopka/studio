#if WINDOWS
using System.Buffers;
using System.Diagnostics;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Win32.SafeHandles;

namespace Skopka.Studio;

// One process per native messaging port. Never open a vault or hold the API pipe between fills.
internal static class BrowserHost
{
    internal const string Extension = "chrome-extension://ldedgokhgkeenpahdcgcomghedpioefi/";

    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    private sealed record FillRequest(string? origin, bool automatic = false, string? action = null,
        Guid? id = null, Guid? ticket = null, BrowserSave? entry = null)
    {
        internal ApiTarget Target => new(action switch
        {
            null => "browser",
            "accounts" => "browserAccounts",
            "select" => "browserSelect",
            "status" => "browserStatus",
            "save" => "browserSave",
            _ => throw new InvalidDataException()
        }, Id: id, Origin: origin, Automatic: automatic, Ticket: ticket, Entry: entry);
    }

    [DllImport("kernel32.dll")]
    private static extern bool GetNamedPipeServerProcessId(SafePipeHandle pipe, out int pid);

    internal static int Run(string[] args)
    {
        if (args[0] != Extension || !Console.IsInputRedirected || !Console.IsOutputRedirected) return 1;
        try
        {
            using var input = Console.OpenStandardInput();
            using var output = Console.OpenStandardOutput();
            Serve(input, output, () => BrowserRegistration.Enabled).GetAwaiter().GetResult();
            return 0;
        }
        catch (Exception) { return 1; } // Never send exception details to the browser or a log.
    }

    internal static async Task Serve(Stream input, Stream output, Func<bool> registered)
    {
        var session = Guid.NewGuid();
        var request = ReadRequest(input);
        if (request == null || !registered()) return;
        using var self = Process.GetCurrentProcess();
        var candidates = Process.GetProcessesByName(self.ProcessName);
        try
        {
            foreach (var studio in candidates)
            {
                if (studio.Id == self.Id) continue;
                var pipe = Connect(studio, self.SessionId);
                if (pipe == null) continue;
                using (pipe) Exchange(pipe, output, session, request);
                request = null; // Do not retain a save request while the browser is idle.

                // Exit with the verified Studio process, even when the browser is idle.
                var exited = studio.WaitForExitAsync();
                while (!exited.IsCompleted)
                {
                    var read = Task.Run(() => ReadRequest(input));
                    if (await Task.WhenAny(read, exited) == exited) return;
                    request = await read;
                    if (request == null || !registered()) return;
                    using var next = Connect(studio, self.SessionId);
                    if (next == null) break;
                    Exchange(next, output, session, request);
                    request = null;
                }
                break;
            }
            WriteFrame(output, """{"error":"offline"}"""u8);
        }
        finally { foreach (var process in candidates) process.Dispose(); }
    }

    private static FillRequest? ReadRequest(Stream input)
    {
        Span<byte> header = stackalloc byte[4];
        int read = input.Read(header);
        if (read == 0) return null;
        input.ReadExactly(header[read..]);
        int length = BitConverter.ToInt32(header);
        if (length is < 2 or > 8192) throw new InvalidDataException();
        var data = new byte[length];
        try
        {
            input.ReadExactly(data);
            return JsonSerializer.Deserialize<FillRequest>(data) ?? throw new InvalidDataException();
        }
        finally { CryptographicOperations.ZeroMemory(data); }
    }

    private static NamedPipeClientStream? Connect(Process process, int session)
    {
        var pipe = new NamedPipeClientStream(".", $"Skopka.Studio.password.v1.{process.Id}",
            PipeDirection.InOut, PipeOptions.Asynchronous, TokenImpersonationLevel.Identification);
        try
        {
            if (process.SessionId == session && !process.HasExited &&
                string.Equals(process.MainModule?.FileName, Environment.ProcessPath, StringComparison.OrdinalIgnoreCase))
            {
                pipe.Connect(1500);
                if (GetNamedPipeServerProcessId(pipe.SafePipeHandle, out int pid) &&
                    pid == process.Id && !process.HasExited) return pipe;
            }
        }
        catch (Exception ex) when (ex is TimeoutException or InvalidOperationException or
            UnauthorizedAccessException or IOException or System.ComponentModel.Win32Exception) { }
        pipe.Dispose();
        return null;
    }

    private static void WriteFrame(Stream stream, ReadOnlySpan<byte> data)
    {
        stream.Write(BitConverter.GetBytes(data.Length));
        stream.Write(data);
        stream.Flush();
    }

    private static void Exchange(Stream pipe, Stream output, Guid session, FillRequest request)
    {
        var query = new PasswordRequest(session, null, null, null, false, request.Target);
        if (!query.Valid) throw new InvalidDataException();
        var payload = JsonSerializer.SerializeToUtf8Bytes(query);
        try
        {
            if (payload.Length > 8192) throw new InvalidDataException();
            WriteFrame(pipe, payload);
        }
        finally { CryptographicOperations.ZeroMemory(payload); }
        Span<byte> header = stackalloc byte[4];
        pipe.ReadExactly(header);
        int size = BitConverter.ToInt32(header);
        if (size == LocalApiServer.Denied)
        {
            WriteFrame(output, """{"error":"denied"}"""u8);
            return;
        }
        if (request.action is "accounts" or "status" or "save")
        {
            if (size is < 2 or > BrowserSite.MaxListBytes) throw new InvalidDataException();
            var list = new byte[size];
            try
            {
                pipe.ReadExactly(list);
                WriteFrame(output, list);
            }
            finally { CryptographicOperations.ZeroMemory(list); }
            return;
        }
        pipe.ReadExactly(header);
        int login = BitConverter.ToInt32(header);
        pipe.ReadExactly(header);
        int granted = BitConverter.ToInt32(header);
        if (granted is not (0 or 1) || (request.automatic && granted != 1)) throw new InvalidDataException();
        if (size is <= 0 or > 65536 || login is < 0 or > 65536 || ((size | login) & 1) != 0)
            throw new InvalidDataException();

        // The native messaging protocol requires JSON. Avoid immutable password strings here.
        var raw = new byte[login + size];
        var message = new ArrayBufferWriter<byte>(3 * raw.Length + 256);
        try
        {
            pipe.ReadExactly(raw);
            using var writer = new Utf8JsonWriter(message);
            writer.WriteStartObject();
            writer.WriteBoolean("session", granted == 1);
            writer.WriteString("login", MemoryMarshal.Cast<byte, char>(raw.AsSpan(0, login)));
            writer.WriteString("password", MemoryMarshal.Cast<byte, char>(raw.AsSpan(login)));
            writer.WriteEndObject();
            writer.Flush();
            WriteFrame(output, message.WrittenSpan);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(raw);
            message.Clear();
        }
    }
}
#endif
