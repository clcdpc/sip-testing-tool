using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;

namespace Clc.Sip.Desktop.Services;

internal static class AtomicFile
{
    public static async Task WriteAsync(string path, Func<Stream, Task> write, Action? beforeWindowsPublication = null)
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
            else if (OperatingSystem.IsWindows()) { ReplaceWindowsFile(temporary, path, acl!, beforeWindowsPublication); }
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

    [StructLayout(LayoutKind.Sequential)]
    private readonly record struct WindowsFileId(ulong Volume, ulong IdLow, ulong IdHigh);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandleEx(SafeFileHandle file, int informationClass,
        out WindowsFileId information, uint informationSize);

    [SupportedOSPlatform("windows")]
    private static WindowsFileId GetWindowsFileId(FileStream file)
    {
        const int fileIdInfo = 18;
        if (!GetFileInformationByHandleEx(file.SafeFileHandle, fileIdInfo, out var id,
            (uint)Marshal.SizeOf<WindowsFileId>()))
        {
            throw new Win32Exception(Marshal.GetLastPInvokeError());
        }
        return id;
    }

    [DllImport("kernel32.dll", EntryPoint = "CreateHardLinkW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateHardLink(string link, string existing, IntPtr reserved);

    [DllImport("ktmw32.dll", SetLastError = true)]
    private static extern SafeFileHandle CreateTransaction(IntPtr security, IntPtr unitOfWork,
        uint options, uint isolationLevel, uint isolationFlags, uint timeout, IntPtr description);

    [DllImport("kernel32.dll", EntryPoint = "MoveFileTransactedW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool MoveFileTransacted(string source, string destination, IntPtr progress,
        IntPtr data, uint flags, SafeFileHandle transaction);

    [DllImport("ktmw32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CommitTransaction(SafeFileHandle transaction);

    private static FileStream OpenWindowsSnapshot(string path) =>
        File.Open(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);

    [SupportedOSPlatform("windows")]
    private static void ReplaceWindowsFile(string temporary, string path, FileSecurity privateAcl, Action? beforePublication)
    {
        var temporaryFile = new FileInfo(temporary);
        if (!SameDacl(temporaryFile.GetAccessControl(AccessControlSections.Access), privateAcl))
        {
            throw new UnauthorizedAccessException("The temporary export ACL changed before publication.");
        }

        using var original = OpenWindowsSnapshot(path);
        var destinationId = GetWindowsFileId(original);
        var destinationAcl = original.GetAccessControl();
        var staged = Path.Combine(Path.GetDirectoryName(path)!, ".sip-testing-tool-" + Guid.NewGuid().ToString("N") + ".stage");
        if (!CreateHardLink(staged, path, IntPtr.Zero)) { throw new Win32Exception(Marshal.GetLastPInvokeError()); }
        try
        {
            using (var donor = OpenWindowsSnapshot(staged))
            {
                if (GetWindowsFileId(donor) != destinationId)
                {
                    throw new IOException("The export destination changed during staging.");
                }
            }

            // Merge the destination's metadata through its temporary hard link, keeping the destination name bound.
            File.Replace(temporary, staged, destinationBackupFileName: null, ignoreMetadataErrors: false);
            var stagedFile = new FileInfo(staged);
            if (!SameDacl(stagedFile.GetAccessControl(AccessControlSections.Access), destinationAcl))
            {
                // ReplaceFile can leave the source DACL on the staged file; restore it before publication.
                var restoredAcl = new FileSecurity();
                restoredAcl.SetSecurityDescriptorBinaryForm(destinationAcl.GetSecurityDescriptorBinaryForm(), AccessControlSections.Access);
                stagedFile.SetAccessControl(restoredAcl);
            }
            if (!SameDacl(stagedFile.GetAccessControl(AccessControlSections.Access), destinationAcl))
            {
                throw new UnauthorizedAccessException("The replacement did not retain the destination ACL.");
            }
            beforePublication?.Invoke();
            PublishWindowsFile(staged, path, destinationId, destinationAcl);
        }
        catch
        {
            TryDelete(staged);
            throw;
        }
    }

    [SupportedOSPlatform("windows")]
    private static void PublishWindowsFile(string staged, string path, WindowsFileId destinationId, FileSecurity destinationAcl)
    {
        using var transaction = CreateTransaction(IntPtr.Zero, IntPtr.Zero, 0, 0, 0, 0, IntPtr.Zero);
        if (transaction.IsInvalid) { throw new Win32Exception(Marshal.GetLastPInvokeError()); }

        // Reserve the name before checking its still-visible, committed file. Closing without committing rolls back the move.
        const uint replaceExisting = 1;
        if (!MoveFileTransacted(staged, path, IntPtr.Zero, IntPtr.Zero, replaceExisting, transaction))
        {
            throw new IOException("The export destination changed or could not be reserved for replacement.",
                new Win32Exception(Marshal.GetLastPInvokeError()));
        }
        try
        {
            using var current = OpenWindowsSnapshot(path);
            if (GetWindowsFileId(current) != destinationId || !SameDacl(current.GetAccessControl(), destinationAcl))
            {
                throw new IOException("The export destination changed during staging.");
            }
        }
        catch (FileNotFoundException error)
        {
            throw new IOException("The export destination changed during staging.", error);
        }
        if (!CommitTransaction(transaction)) { throw new Win32Exception(Marshal.GetLastPInvokeError()); }
    }

    [SupportedOSPlatform("windows")]
    private static bool SameDacl(FileSecurity left, FileSecurity right)
    {
        if (left.AreAccessRulesProtected != right.AreAccessRulesProtected) { return false; }
        var leftAcl = new RawSecurityDescriptor(left.GetSecurityDescriptorBinaryForm(), 0).DiscretionaryAcl;
        var rightAcl = new RawSecurityDescriptor(right.GetSecurityDescriptorBinaryForm(), 0).DiscretionaryAcl;
        if (leftAcl is null || rightAcl is null) { return leftAcl is null && rightAcl is null; }
        var leftBytes = new byte[leftAcl.BinaryLength];
        var rightBytes = new byte[rightAcl.BinaryLength];
        leftAcl.GetBinaryForm(leftBytes, 0);
        rightAcl.GetBinaryForm(rightBytes, 0);
        return leftBytes.AsSpan().SequenceEqual(rightBytes);
    }

    private static void TryDelete(string path)
    {
        try { File.Delete(path); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }
}
