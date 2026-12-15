using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using Kp = KeePassXC.Kdbx;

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

    // The worker reports categories only. No exception text or entry data in diagnostics.
    private enum Failure { Reader = 10, File, Authentication, InvalidFile, Unsupported, Limit, Entries }

    private static InvalidDataException ReadError(Failure failure) => new(Ui.Text(failure switch
    {
        Failure.File => "Не удалось прочитать файл KeePass. Проверьте доступ к файлу.",
        Failure.Authentication => "Не удалось открыть базу KeePass. Проверьте пароль и целостность файла. Вход с ключевым файлом не поддерживается.",
        Failure.InvalidFile => "Нарушена структура или целостность файла KDBX. Проверьте его в KeePass.",
        Failure.Unsupported => "Studio не поддерживает формат или параметры этой базы KeePass.",
        Failure.Limit => "При чтении базы KeePass превышен лимит времени, памяти или размера данных.",
        Failure.Entries => "База KeePass открыта, но не удалось обработать записи или группы.",
        _ => "Не удалось завершить чтение базы KeePass. Повторите импорт."
    }));

    // KDBX can request expensive key derivation and compression before entry validation.
    // Parse in a disposable process. Credentials never appear in arguments or environment.
    internal static int Worker()
    {
        var failure = Failure.Reader;
        try
        {
            using var input = Console.OpenStandardInput();
            var request = JsonSerializer.Deserialize<string[]>(input)!;
            failure = Failure.File;
            using var file = File.OpenRead(request[0]);
            Check(file.Length, KeePassLimit);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
            using var db = Kp.KdbxDatabase.OpenWithPassword(request[0], request[1], null, timeout.Token);
            failure = Failure.Entries;
            var entries = TransferFormats.ReadKeePass(db, timeout.Token);
            var bytes = JsonSerializer.SerializeToUtf8Bytes(entries, KeePassJson);
            try
            {
                failure = Failure.Limit;
                Check(bytes.Length, StudioLimit);
                failure = Failure.Reader;
                using var output = new BinaryWriter(Console.OpenStandardOutput());
                output.Write(bytes.Length);
                output.Write(bytes);
            }
            finally { CryptographicOperations.ZeroMemory(bytes); }
            return 0;
        }
        catch (Kp.KdbxException ex)
        {
            return (int)(ex.Code switch
            {
                Kp.KdbxErrorCode.Authentication or Kp.KdbxErrorCode.Credential => Failure.Authentication,
                Kp.KdbxErrorCode.Format or Kp.KdbxErrorCode.Integrity => Failure.InvalidFile,
                Kp.KdbxErrorCode.Unsupported => Failure.Unsupported,
                Kp.KdbxErrorCode.ResourceLimit => Failure.Limit,
                _ => failure
            });
        }
        catch (Exception ex) when (ex is OperationCanceledException or OutOfMemoryException) { return (int)Failure.Limit; }
        catch { return (int)failure; }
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
                if (!child.HasExited && child.WorkingSet64 > 768L * 1024 * 1024) limit.Cancel();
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
                token.ThrowIfCancellationRequested();
                if (limit.IsCancellationRequested) throw ReadError(Failure.Limit);
                if (child.ExitCode != 0) throw ReadError((Failure)child.ExitCode);
                return JsonSerializer.Deserialize<TransferFormats.KeePassGroup>(bytes, KeePassJson) ?? throw VaultArchive.Invalid();
            }
            finally { CryptographicOperations.ZeroMemory(bytes); }
        }
        catch (EndOfStreamException)
        {
            // Failed opens exit without emitting an archive. The watchdog still bounds this wait.
            child.WaitForExit();
            token.ThrowIfCancellationRequested();
            throw ReadError(limit.IsCancellationRequested ? Failure.Limit : (Failure)child.ExitCode);
        }
        catch (Exception ex) when (ex is IOException or JsonException)
        {
            token.ThrowIfCancellationRequested();
            throw ReadError(limit.IsCancellationRequested ? Failure.Limit : Failure.Reader);
        }
        finally { Stop(); }
    }
}
