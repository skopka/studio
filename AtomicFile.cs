using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;

namespace Skopka.Studio;

internal static class AtomicFile
{
    [DllImport("libstudio-files.so", EntryPoint = "studio_private")]
    private static extern int LinuxPrivate(SafeFileHandle fd);
    [DllImport("libstudio-mac.dylib", EntryPoint = "studio_private")]
    private static extern int MacPrivate(SafeFileHandle fd);
    [DllImport("libstudio-files.so", EntryPoint = "studio_prepare")]
    private static extern int LinuxPrepare(string path, string temp, SafeFileHandle fd, int config);
    [DllImport("libstudio-mac.dylib", EntryPoint = "studio_prepare")]
    private static extern int MacPrepare(string path, string temp, SafeFileHandle fd, int config);

    private static UnauthorizedAccessException Permissions() =>
        new(Ui.Text("Не удалось сохранить права или атрибуты файла. Исходный файл не изменён."));

    internal static FileStream CreatePrivate(string path)
    {
        FileStream? stream = null;
        try
        {
            if (OperatingSystem.IsWindows())
            {
                using var user = WindowsIdentity.GetCurrent();
                var acl = new FileSecurity();
                acl.SetAccessRuleProtection(true, false);
                acl.AddAccessRule(new FileSystemAccessRule(user.User!, FileSystemRights.FullControl, AccessControlType.Allow));
                stream = new FileInfo(path).Create(FileMode.CreateNew, FileSystemRights.Write | FileSystemRights.ReadPermissions,
                    FileShare.None, 4096, FileOptions.None, acl);
                var actual = stream.GetAccessControl();
                if (actual.GetOwner(typeof(SecurityIdentifier)) as SecurityIdentifier != user.User ||
                    !actual.AreAccessRulesProtected || actual.GetAccessRules(true, true, typeof(SecurityIdentifier)) is not
                        [FileSystemAccessRule { AccessControlType: AccessControlType.Allow, FileSystemRights: FileSystemRights.FullControl } rule] ||
                    !rule.IdentityReference.Equals(user.User)) throw Permissions();
            }
            else
            {
                stream = new FileStream(path, new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write,
                    Share = FileShare.None, UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite });
                if ((OperatingSystem.IsMacOS() ? MacPrivate(stream.SafeFileHandle) : LinuxPrivate(stream.SafeFileHandle)) != 0)
                    throw Permissions();
            }
            return stream;
        }
        catch (Exception ex)
        {
            if (stream != null) { stream.Dispose(); File.Delete(path); }
            if (ex is DllNotFoundException or EntryPointNotFoundException) throw Permissions();
            throw;
        }
    }

    [SupportedOSPlatform("windows")]
    internal static bool SameDacl(RawSecurityDescriptor expected, RawSecurityDescriptor actual)
    {
        // Windows may mark an inherited DACL as processed (AI). Keep every other
        // control bit, including protection and auto-inherit requests, and all ACE bytes.
        if (((expected.ControlFlags ^ actual.ControlFlags) & ~ControlFlags.DiscretionaryAclAutoInherited) != 0)
            return false;
        var left = expected.DiscretionaryAcl;
        var right = actual.DiscretionaryAcl;
        if (left == null || right == null) return left == right;
        if (left.BinaryLength != right.BinaryLength) return false;
        var a = new byte[left.BinaryLength];
        var b = new byte[right.BinaryLength];
        left.GetBinaryForm(a, 0);
        right.GetBinaryForm(b, 0);
        return a.AsSpan().SequenceEqual(b);
    }

    [SupportedOSPlatform("windows")]
    private static void PreserveDacl(string path, string temp)
    {
        const AccessControlSections access = AccessControlSections.Access;
        static byte[] Read(string file) => new FileInfo(file).GetAccessControl(access).GetSecurityDescriptorBinaryForm();
        var original = Read(path);
        var expected = new RawSecurityDescriptor(original, 0);
        if (SameDacl(expected, new RawSecurityDescriptor(Read(temp), 0))) return;

        var acl = new FileSecurity();
        acl.SetSecurityDescriptorBinaryForm(original, access);
        new FileInfo(temp).SetAccessControl(acl);
        if (!SameDacl(expected, new RawSecurityDescriptor(Read(temp), 0)))
            throw new UnauthorizedAccessException(Ui.Text("Не удалось сохранить права доступа к файлу."));
    }

    [StructLayout(LayoutKind.Explicit, Size = 52)]
    private struct FileInfoByHandle
    {
        [FieldOffset(40)] public uint Links;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle file, out FileInfoByHandle info);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern nint FindFirstStreamW(string path, int level, [Out] byte[] data, uint flags);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool FindNextStreamW(nint search, [Out] byte[] data);
    [DllImport("kernel32.dll")]
    private static extern bool FindClose(nint search);

    [SupportedOSPlatform("windows")]
    private static void PrepareWindows(string path, string temp, bool config)
    {
        using var source = File.OpenHandle(path, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete);
        if (!GetFileInformationByHandle(source, out var info) || info.Links != 1) throw Permissions();

        // A rename would silently discard alternate streams, including Zone.Identifier.
        const int streamEnd = 38; // ERROR_HANDLE_EOF
        var data = new byte[8 + 296 * sizeof(char)];
        var search = FindFirstStreamW(path, 0, data, 0);
        if (search == -1) throw Permissions();
        try
        {
            if (FindNextStreamW(search, data) || Marshal.GetLastPInvokeError() != streamEnd)
                throw new IOException(Ui.Text("У файла есть дополнительные потоки данных. Сохраните изменения в новый файл."));
        }
        finally { FindClose(search); }

        const AccessControlSections ids = AccessControlSections.Owner | AccessControlSections.Group;
        var from = new FileInfo(path).GetAccessControl(ids);
        var to = new FileInfo(temp).GetAccessControl(ids);
        if (!Equals(from.GetOwner(typeof(SecurityIdentifier)), to.GetOwner(typeof(SecurityIdentifier))) ||
            config && !Equals(from.GetGroup(typeof(SecurityIdentifier)), to.GetGroup(typeof(SecurityIdentifier))))
            throw Permissions();

        const FileAttributes copy = FileAttributes.Hidden | FileAttributes.System | FileAttributes.NotContentIndexed;
        const FileAttributes ignore = FileAttributes.Archive | FileAttributes.Normal;
        var attrs = File.GetAttributes(path);
        var staged = File.GetAttributes(temp);
        if ((attrs & FileAttributes.ReadOnly) != 0 || ((attrs ^ staged) & ~(copy | ignore)) != 0) throw Permissions();
        if (((attrs ^ staged) & copy) != 0)
        {
            File.SetAttributes(temp, (attrs & copy) | FileAttributes.Archive);
            if (((File.GetAttributes(temp) ^ attrs) & ~ignore) != 0) throw Permissions();
        }
        if (config) PreserveDacl(path, temp);
    }

    internal static void WriteText(string path, string text) => Write(path, System.Text.Encoding.UTF8.GetBytes(text));

    // Studio state, new exports and backups are always private. Only an explicit
    // configuration overwrite may inherit existing permissions from a destination.
    internal static void Write(string path, byte[] data, bool overwrite = true, Action? check = null) =>
        Commit(path, data, overwrite, check, config: false);

    internal static void WriteConfiguration(string path, byte[] data, bool overwrite, Action? check = null) =>
        Commit(path, data, overwrite, check, config: true);

    private static bool Exists(string path)
    {
        try
        {
            var attrs = File.GetAttributes(path);
            if ((attrs & FileAttributes.ReparsePoint) != 0) throw new IOException(Ui.Text("Нельзя заменять ссылку."));
            if ((attrs & FileAttributes.Directory) != 0) throw Permissions();
            return true;
        }
        catch (FileNotFoundException) { return false; }
    }

    private static void Commit(string path, byte[] data, bool overwrite, Action? check, bool config)
    {
        path = Path.GetFullPath(path);
        bool replace = overwrite && Exists(path);
        var temp = Path.Combine(Path.GetDirectoryName(path)!, $".studio-{Guid.NewGuid():N}.tmp");
        var stream = CreatePrivate(temp);
        bool moved = false;
        try
        {
            using (stream)
            {
                stream.Write(data);
                stream.Flush(true);
                check?.Invoke();
                if (replace && !OperatingSystem.IsWindows())
                {
                    int result = OperatingSystem.IsMacOS()
                        ? MacPrepare(path, temp, stream.SafeFileHandle, config ? 1 : 0)
                        : LinuxPrepare(path, temp, stream.SafeFileHandle, config ? 1 : 0);
                    if (result != 0) throw Permissions();
                    stream.Flush(true);
                }
            }
            if (replace && OperatingSystem.IsWindows()) PrepareWindows(path, temp, config);
            if (replace && !Exists(path)) throw new IOException(Ui.Text("Файл изменился. Откройте его заново."));
            File.Move(temp, path, replace);
            moved = true;
        }
        finally { if (!moved) File.Delete(temp); }
    }
}
