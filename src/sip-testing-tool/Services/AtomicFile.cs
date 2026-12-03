using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;

namespace Clc.Sip.Desktop.Services;

internal static class AtomicFile
{
    public static async Task WriteAsync(string path, Func<Stream, Task> write)
    {
        path = Path.GetFullPath(path);
        var directory = Path.GetDirectoryName(path)!;
        var temporary = Path.Combine(directory, ".sip-testing-tool-" + Guid.NewGuid().ToString("N") + ".tmp");
        var replacing = File.Exists(path);
        var acl = OperatingSystem.IsWindows() ? PrivateWindowsAcl() : null;
        var created = false;
        try
        {
            await using (var stream = OperatingSystem.IsWindows()
                ? CreateWindowsFile(temporary, acl!)
                : new FileStream(temporary, new FileStreamOptions
                {
                    Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None,
                    Options = FileOptions.Asynchronous, UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite
                }))
            {
                created = true;
                // Some filesystems accept creation permissions without enforcing them.
                if (OperatingSystem.IsWindows())
                {
                    if (stream.GetAccessControl().GetSecurityDescriptorSddlForm(AccessControlSections.Access) !=
                        acl!.GetSecurityDescriptorSddlForm(AccessControlSections.Access))
                    {
                        throw new UnauthorizedAccessException("The filesystem did not apply the private export ACL.");
                    }
                }
                else if ((File.GetUnixFileMode(stream.SafeFileHandle) & ~(UnixFileMode.UserRead | UnixFileMode.UserWrite)) != 0)
                {
                    throw new UnauthorizedAccessException("The filesystem did not apply private export permissions.");
                }
                await write(stream).ConfigureAwait(false);
                stream.Flush(flushToDisk: true);
            }

            if (!replacing && !OperatingSystem.IsWindows())
            {
                // Unix File.Move checks existence before rename. link() claims the new name atomically.
                if (Link(temporary, path) != 0) { throw new IOException(Marshal.GetLastPInvokeErrorMessage()); }
                return;
            }
            if (!replacing) { File.Move(temporary, path); }
            else if (OperatingSystem.IsWindows()) { ReplaceWindowsFile(temporary, path, acl!); }
            else { File.Replace(temporary, path, destinationBackupFileName: null); }
            created = false;
        }
        finally
        {
            if (created) { TryDelete(temporary); }
        }
    }

    [DllImport("libc", EntryPoint = "link", CharSet = CharSet.Ansi, SetLastError = true)]
    private static extern int Link(string existingPath, string newPath);

    [SupportedOSPlatform("windows")]
    private static FileSecurity PrivateWindowsAcl()
    {
        using var identity = WindowsIdentity.GetCurrent();
        var acl = new FileSecurity();
        acl.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        acl.AddAccessRule(new FileSystemAccessRule(identity.User!, FileSystemRights.FullControl, AccessControlType.Allow));
        return acl;
    }

    [SupportedOSPlatform("windows")]
    private static FileStream CreateWindowsFile(string path, FileSecurity acl) =>
        new FileInfo(path).Create(FileMode.CreateNew, FileSystemRights.Write | FileSystemRights.ReadPermissions,
            FileShare.None, 4096, FileOptions.Asynchronous, acl);

    [SupportedOSPlatform("windows")]
    private static void ReplaceWindowsFile(string temporary, string path, FileSecurity acl)
    {
        // Without a backup, ReplaceFile can lose the original on a late rename failure.
        var backup = Path.Combine(Path.GetDirectoryName(path)!, ".sip-testing-tool-" + Guid.NewGuid().ToString("N") + ".bak");
        using (CreateWindowsFile(backup, acl)) { }
        try
        {
            File.Replace(temporary, path, backup, ignoreMetadataErrors: false);
        }
        catch (IOException error) when (error.HResult == unchecked((int)0x80070499)) // ERROR_UNABLE_TO_MOVE_REPLACEMENT_2
        {
            // The original now has the backup name. Never overwrite a concurrent writer during recovery.
            try { File.Move(backup, path); }
            catch (IOException) { error.Data["OriginalFile"] = backup; }
            catch (UnauthorizedAccessException) { error.Data["OriginalFile"] = backup; }
            throw;
        }
        catch
        {
            TryDelete(backup);
            throw;
        }
        TryDelete(backup);
    }

    private static void TryDelete(string path)
    {
        try { File.Delete(path); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
