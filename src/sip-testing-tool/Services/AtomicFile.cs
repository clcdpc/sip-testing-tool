using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;

namespace Clc.Sip.Desktop.Services;

internal static class AtomicFile
{
    public static async Task WriteAsync(string path, Func<Stream, Task> write, bool overwrite = true,
        Action? beforeWindowsPublication = null)
    {
        path = Path.GetFullPath(path);
        var directory = Path.GetDirectoryName(path)!;
        var temporary = Path.Combine(directory, ".sip-testing-tool-" + Guid.NewGuid().ToString("N") + ".tmp");
        var replacing = overwrite && File.Exists(path);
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
            else if (OperatingSystem.IsWindows())
            {
                ReplaceWindowsFile(temporary, path, acl!, beforeWindowsPublication);
                return;
            }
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

    [DllImport("ktmw32.dll", SetLastError = true)]
    private static extern SafeFileHandle CreateTransaction(IntPtr security, IntPtr unitOfWork,
        uint options, uint isolationLevel, uint isolationFlags, uint timeout, IntPtr description);

    [DllImport("kernel32.dll", EntryPoint = "CopyFileTransactedW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CopyFileTransacted(string source, string destination, IntPtr progress,
        IntPtr data, IntPtr cancel, uint flags, SafeFileHandle transaction);

    [DllImport("kernel32.dll", EntryPoint = "CreateFileTransactedW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle OpenFileTransacted(string path, uint access, uint share, IntPtr security,
        uint disposition, uint attributes, IntPtr template, SafeFileHandle transaction, IntPtr miniVersion, IntPtr reserved);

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
        using var contents = OpenWindowsSnapshot(temporary);
        if (!SameDacl(contents.GetAccessControl(), privateAcl))
        {
            throw new UnauthorizedAccessException("The temporary export ACL changed before publication.");
        }

        using var original = OpenWindowsSnapshot(path);
        var destinationId = GetWindowsFileId(original);
        var destinationAcl = original.GetAccessControl();

        using var transaction = CreateTransaction(IntPtr.Zero, IntPtr.Zero, 0, 0, 0, 0, IntPtr.Zero);
        if (transaction.IsInvalid) { throw new Win32Exception(Marshal.GetLastPInvokeError()); }

        var staged = Path.Combine(Path.GetDirectoryName(path)!, ".sip-testing-tool-" + Guid.NewGuid().ToString("N") + ".stage");
        PrepareWindowsStage(contents, staged, path, destinationAcl, transaction);
        beforePublication?.Invoke();
        PublishWindowsFile(staged, path, destinationId, destinationAcl, transaction);
    }

    [SupportedOSPlatform("windows")]
    private static void PrepareWindowsStage(Stream contents, string staged, string path, FileSecurity destinationAcl,
        SafeFileHandle transaction)
    {
        // A file created inside the transaction is invisible to other readers until commit, even with a broad DACL.
        const uint failIfExists = 1;
        if (!CopyFileTransacted(path, staged, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, failIfExists, transaction))
        {
            throw new Win32Exception(Marshal.GetLastPInvokeError());
        }

        const FileSystemRights access = FileSystemRights.Write | FileSystemRights.Synchronize
            | FileSystemRights.ReadPermissions | FileSystemRights.ChangePermissions;
        using var handle = OpenFileTransacted(staged, (uint)access, (uint)(FileShare.ReadWrite | FileShare.Delete),
            IntPtr.Zero, (uint)FileMode.Open, (uint)FileAttributes.Normal, IntPtr.Zero, transaction, IntPtr.Zero, IntPtr.Zero);
        if (handle.IsInvalid) { throw new Win32Exception(Marshal.GetLastPInvokeError()); }

        using var stage = new FileStream(handle, FileAccess.Write);
        // Truncating the unnamed stream leaves the destination's copied alternate streams in place.
        stage.SetLength(0);
        contents.CopyTo(stage);
        stage.Flush(flushToDisk: true);

        var acl = new FileSecurity();
        acl.SetSecurityDescriptorBinaryForm(destinationAcl.GetSecurityDescriptorBinaryForm(), AccessControlSections.Access);
        stage.SetAccessControl(acl);
        if (!SameDacl(stage.GetAccessControl(), destinationAcl))
        {
            throw new UnauthorizedAccessException("The replacement did not retain the destination ACL.");
        }
    }

    [SupportedOSPlatform("windows")]
    private static void PublishWindowsFile(string staged, string path, WindowsFileId destinationId, FileSecurity destinationAcl,
        SafeFileHandle transaction)
    {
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
