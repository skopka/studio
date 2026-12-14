using System.Security.Cryptography;
using ICSharpCode.SharpZipLib.Zip;

namespace Skopka.Studio;

internal static class TransferZip
{
    internal const int Limit = 16 * 1024 * 1024;

    internal static byte[] Pack(byte[] data, string extension, string password)
    {
        if (data.Length is 0 or > Limit || string.IsNullOrEmpty(password)) throw VaultArchive.Invalid();
        using var buffer = new MemoryStream();
        using (var zip = new ZipOutputStream(buffer) { IsStreamOwner = false, Password = password })
        {
            zip.PutNextEntry(new ZipEntry("secrets." + extension) { AESKeySize = 256, Size = data.Length });
            zip.Write(data);
            zip.CloseEntry();
            zip.Finish();
        }
        return buffer.ToArray();
    }

    // Never extract archive paths. Only one bounded, password-protected document is accepted.
    internal static byte[] Unpack(byte[] bytes, string password)
    {
        byte[]? data = null;
        try
        {
            using var zip = new ZipFile(new MemoryStream(bytes, false)) { Password = password };
            if (zip.Count != 1 || zip[0] is not { IsFile: true, IsCrypted: true, AESKeySize: 256, Size: > 0 and <= Limit } entry)
                throw new InvalidDataException();
            using var input = zip.GetInputStream(entry);
            data = new byte[(int)entry.Size];
            input.ReadExactly(data);
            if (input.ReadByte() != -1) throw new InvalidDataException();
            return data;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (data != null) CryptographicOperations.ZeroMemory(data);
            throw new InvalidDataException(Ui.Text("Проверьте пароль и архив. Нужен ZIP AES-256 с одним файлом до 16 МБ."));
        }
    }
}
