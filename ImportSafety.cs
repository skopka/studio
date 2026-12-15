using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;

namespace Skopka.Studio;

internal static class ImportSafety
{
    internal const int StudioLimit = 128 * 1024 * 1024;
    internal const int RecoveryLimit = 512 * 1024 * 1024;
    internal const int KeePassLimit = 64 * 1024 * 1024;
    private static readonly JsonSerializerOptions KeePassJson = new() { MaxDepth = 256 };

    internal static void Check(long size, int limit)
    {
        if (size <= 0 || size > limit) throw new InvalidDataException(Ui.Text("Превышен допустимый размер файла импорта."));
    }

    // KDBX can request expensive key derivation and compression before entry validation.
    // Parse in a disposable process. Credentials never appear in arguments or environment.
    internal static int Worker()
    {
        try
        {
            using var input = Console.OpenStandardInput();
            var request = JsonSerializer.Deserialize<string[]>(input)!;
            using var file = File.OpenRead(request[0]);
            Check(file.Length, KeePassLimit);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
            var entries = TransferFormats.ReadKeePass(request[0], request[1], timeout.Token);
            var bytes = JsonSerializer.SerializeToUtf8Bytes(entries, KeePassJson);
            try
            {
                Check(bytes.Length, StudioLimit);
                using var output = new BinaryWriter(Console.OpenStandardOutput());
                output.Write(bytes.Length);
                output.Write(bytes);
            }
            finally { CryptographicOperations.ZeroMemory(bytes); }
            return 0;
        }
        catch { return 1; }
    }

    internal static TransferFormats.KeePassGroup ReadDatabase(string path, string? password, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        Check(new FileInfo(path).Length, KeePassLimit);
        if (password == null) throw VaultArchive.Invalid();
        var start = new ProcessStartInfo(Environment.ProcessPath!)
        {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true
        };
        if (Path.GetFileNameWithoutExtension(start.FileName).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
            start.ArgumentList.Add(System.Reflection.Assembly.GetEntryAssembly()!.Location);
        start.ArgumentList.Add("--kdbx-reader");
        start.Environment["DOTNET_GCHeapHardLimit"] = "20000000";
        using var child = Process.Start(start) ?? throw VaultArchive.Invalid();
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(TimeSpan.FromSeconds(60));
        void Stop()
        {
            try { if (!child.HasExited) child.Kill(); }
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { }
        }
        using var cancel = limit.Token.Register(Stop);
        using var monitor = new Timer(_ =>
        {
            try
            {
                child.Refresh();
                if (!child.HasExited && child.WorkingSet64 > 768L * 1024 * 1024) Stop();
            }
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { }
        }, null, 100, 100);
        try
        {
            _ = child.StandardError.BaseStream.CopyToAsync(Stream.Null);
            JsonSerializer.Serialize(child.StandardInput.BaseStream, new[] { Path.GetFullPath(path), password });
            child.StandardInput.Close();
            using var reader = new BinaryReader(child.StandardOutput.BaseStream);
            int length = reader.ReadInt32();
            Check(length, StudioLimit);
            var bytes = new byte[length];
            try
            {
                reader.BaseStream.ReadExactly(bytes);
                child.WaitForExit();
                if (child.ExitCode != 0 || limit.IsCancellationRequested) throw VaultArchive.Invalid();
                return JsonSerializer.Deserialize<TransferFormats.KeePassGroup>(bytes, KeePassJson) ?? throw VaultArchive.Invalid();
            }
            finally { CryptographicOperations.ZeroMemory(bytes); }
        }
        catch (Exception ex) when (ex is IOException or JsonException)
        {
            throw new InvalidDataException(Ui.Text("Проверьте пароль и файл KDBX. Нужны записи с названием и паролем или заметкой."));
        }
        finally { Stop(); }
    }
}
