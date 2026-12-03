using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;

namespace Clc.Sip.Desktop.Services;

internal static class AtomicFile
{
    public static async Task WriteAsync(string path, Func<Stream, Task> write, bool overwrite = true)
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

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct FileRenameInfo
    {
        public uint Flags;
        public IntPtr RootDirectory;
        public uint FileNameLength;
        public char FileName;
    }

    [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle OpenForRename(string path, uint access, uint share, IntPtr security,
        uint disposition, uint attributes, IntPtr template);

    [DllImport("kernel32.dll", EntryPoint = "CreateHardLinkW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateHardLink(string link, string existing, IntPtr reserved);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetFileInformationByHandle(SafeFileHandle handle, int informationClass,
        IntPtr information, uint informationLength);

    [SupportedOSPlatform("windows")]
    private static void ReplaceWindowsFile(string temporary, string path, FileSecurity privateAcl)
    {
        var temporaryFile = new FileInfo(temporary);
        if (!SameDacl(temporaryFile.GetAccessControl(AccessControlSections.Access), privateAcl))
        {
            throw new UnauthorizedAccessException("The temporary export ACL changed before publication.");
        }

        var destinationAcl = new FileInfo(path).GetAccessControl(AccessControlSections.Access);
        var staged = Path.Combine(Path.GetDirectoryName(path)!, ".sip-testing-tool-" + Guid.NewGuid().ToString("N") + ".stage");
        if (!CreateHardLink(staged, path, IntPtr.Zero)) { throw new Win32Exception(Marshal.GetLastPInvokeError()); }
        try
        {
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
            RenameWindowsFile(staged, path);
        }
        finally { TryDelete(staged); }
    }

    [SupportedOSPlatform("windows")]
    private static void RenameWindowsFile(string staged, string path)
    {
        using var handle = OpenForRename(staged, (uint)FileSystemRights.Delete,
            (uint)(FileShare.ReadWrite | FileShare.Delete), IntPtr.Zero, (uint)FileMode.Open,
            (uint)FileAttributes.Normal, IntPtr.Zero);
        if (handle.IsInvalid) { throw new Win32Exception(Marshal.GetLastPInvokeError()); }

        var name = path.ToCharArray();
        var nameOffset = Marshal.OffsetOf<FileRenameInfo>(nameof(FileRenameInfo.FileName)).ToInt32();
        var information = Marshal.AllocHGlobal(nameOffset + (name.Length + 1) * sizeof(char));
        try
        {
            const int replaceExistingWithPosixSemantics = 0x3;
            const int fileRenameInfoEx = 22;
            Marshal.WriteInt32(information, replaceExistingWithPosixSemantics);
            Marshal.WriteIntPtr(information, Marshal.OffsetOf<FileRenameInfo>(nameof(FileRenameInfo.RootDirectory)).ToInt32(), IntPtr.Zero);
            Marshal.WriteInt32(information, Marshal.OffsetOf<FileRenameInfo>(nameof(FileRenameInfo.FileNameLength)).ToInt32(),
                name.Length * sizeof(char));
            Marshal.Copy(name, 0, IntPtr.Add(information, nameOffset), name.Length);
            Marshal.WriteInt16(information, nameOffset + name.Length * sizeof(char), 0);
            // A single rename keeps the target name bound while open readers retain the old file.
            if (!SetFileInformationByHandle(handle, fileRenameInfoEx, information,
                (uint)(nameOffset + (name.Length + 1) * sizeof(char))))
            {
                throw new Win32Exception(Marshal.GetLastPInvokeError());
            }
        }
        finally { Marshal.FreeHGlobal(information); }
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
