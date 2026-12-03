using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using Clc.Sip.Desktop.Services;
using Clc.Sip.Desktop.Tests.TestSupport;

namespace Clc.Sip.Desktop.Tests;

[TestClass]
public sealed class AtomicFileTests
{
    [TestMethod]
    [DataRow(true)]
    [DataRow(false)]
    [OSCondition(OperatingSystems.Windows)]
    [SupportedOSPlatform("windows")]
    public async Task WindowsCreatesPrivateFilesAndPreservesAnIndividualDestinationDacl(bool protectDestination)
    {
        using var scratch = new ScratchDirectory();
        using var identity = WindowsIdentity.GetCurrent();
        var user = identity.User!;
        var everyone = new SecurityIdentifier(WellKnownSidType.WorldSid, null);
        var directory = new DirectoryInfo(scratch.Path);
        var parentAcl = directory.GetAccessControl();
        parentAcl.AddAccessRule(new FileSystemAccessRule(everyone, FileSystemRights.Read,
            InheritanceFlags.ObjectInherit, PropagationFlags.InheritOnly, AccessControlType.Allow));
        directory.SetAccessControl(parentAcl);

        var file = new FileInfo(Path.Combine(scratch.Path, "export.txt"));
        await AtomicFile.WriteAsync(file.FullName, stream =>
        {
            AssertPrivate(((FileStream)stream).GetAccessControl(), user);
            return TranscriptExport.WriteAsync(stream, "--> 9300COtest-secret|", includeCredentials: true);
        });
        AssertPrivate(file.GetAccessControl(), user);
        Assert.AreEqual("--> 9300COtest-secret|", await File.ReadAllTextAsync(file.FullName));

        // A distinct explicit ACE makes a replacement that just keeps the temp ACL detectable.
        var destinationAcl = file.GetAccessControl();
        destinationAcl.SetAccessRuleProtection(protectDestination, preserveInheritance: false);
        destinationAcl.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
            FileSystemRights.Read, AccessControlType.Allow));
        file.SetAccessControl(destinationAcl);
        var expected = file.GetAccessControl().GetSecurityDescriptorSddlForm(AccessControlSections.Access);
        Assert.AreEqual(!protectDestination, file.GetAccessControl().GetAccessRules(false, true, typeof(SecurityIdentifier))
            .Cast<FileSystemAccessRule>().Any(rule => rule.IdentityReference.Equals(everyone)));
        await AtomicFile.WriteAsync(file.FullName, stream =>
        {
            AssertPrivate(((FileStream)stream).GetAccessControl(), user);
            return SettingsStore.ExportAsync(stream, SessionTestData.SampleFields(), includeCredentials: true);
        });
        Assert.AreEqual(expected, file.GetAccessControl().GetSecurityDescriptorSddlForm(AccessControlSections.Access));
        await using var saved = file.OpenRead();
        Assert.AreEqual("test-secret", (await SettingsStore.ImportAsync(saved)).Password);
        CollectionAssert.AreEqual(new[] { file.FullName }, Directory.GetFileSystemEntries(scratch.Path));
    }

    [SupportedOSPlatform("windows")]
    private static void AssertPrivate(FileSecurity security, SecurityIdentifier user)
    {
        Assert.IsTrue(security.AreAccessRulesProtected);
        var rule = security.GetAccessRules(true, true, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>().Single();
        Assert.AreEqual(user, rule.IdentityReference);
        Assert.AreEqual(AccessControlType.Allow, rule.AccessControlType);
        Assert.IsFalse(rule.IsInherited);
    }

    [TestMethod]
    [OSCondition(OperatingSystems.Windows)]
    [SupportedOSPlatform("windows")]
    public async Task DeniedWindowsReplacementPreservesContentAndDacl()
    {
        using var scratch = new ScratchDirectory();
        using var identity = WindowsIdentity.GetCurrent();
        var file = new FileInfo(Path.Combine(scratch.Path, "existing.txt"));
        await File.WriteAllTextAsync(file.FullName, "original");
        var expected = file.GetAccessControl().GetSecurityDescriptorSddlForm(AccessControlSections.Access);
        var writeCompleted = false;
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => AtomicFile.WriteAsync(file.FullName, async stream =>
        {
            await TranscriptExport.WriteAsync(stream, "--> 96");
            // Deny reopening the replacement for the metadata merge while leaving rename permitted.
            var temporary = new DirectoryInfo(scratch.Path).GetFiles("*.tmp").Single();
            var restricted = temporary.GetAccessControl();
            restricted.AddAccessRule(new FileSystemAccessRule(identity.User!, FileSystemRights.ReadData, AccessControlType.Deny));
            temporary.SetAccessControl(restricted);
            writeCompleted = true;
        }));
        Assert.IsTrue(writeCompleted);
        Assert.AreEqual(expected, file.GetAccessControl().GetSecurityDescriptorSddlForm(AccessControlSections.Access));
        Assert.AreEqual("original", await File.ReadAllTextAsync(file.FullName));
        CollectionAssert.AreEqual(new[] { file.FullName }, Directory.GetFileSystemEntries(scratch.Path));
    }

    [TestMethod]
    [OSCondition(OperatingSystems.Linux | OperatingSystems.OSX)]
    [UnsupportedOSPlatform("windows")]
    public async Task UnixTemporaryNewAndReplacementFilesAreOwnerOnly()
    {
        using var scratch = new ScratchDirectory();
        var path = Path.Combine(scratch.Path, "export.txt");
        const UnixFileMode ownerOnly = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        foreach (var message in new[] { "--> 96", "<-- 941AFcafé|" })
        {
            await AtomicFile.WriteAsync(path, stream =>
            {
                Assert.AreEqual(ownerOnly, File.GetUnixFileMode(((FileStream)stream).SafeFileHandle));
                return TranscriptExport.WriteAsync(stream, message);
            });
            Assert.AreEqual(ownerOnly, File.GetUnixFileMode(path));
            Assert.AreEqual(message, await File.ReadAllTextAsync(path));
        }
    }

    [TestMethod]
    public async Task DestinationRemovedDuringWriteIsNotRecreated()
    {
        using var scratch = new ScratchDirectory();
        var path = Path.Combine(scratch.Path, "export.txt");
        await File.WriteAllTextAsync(path, "original");
        await Assert.ThrowsAsync<FileNotFoundException>(() => AtomicFile.WriteAsync(path, async stream =>
        {
            await TranscriptExport.WriteAsync(stream, "--> 96");
            File.Delete(path);
        }));
        Assert.IsEmpty(Directory.GetFileSystemEntries(scratch.Path));
    }

    [TestMethod]
    public async Task DestinationCreatedDuringWriteIsPreserved()
    {
        using var scratch = new ScratchDirectory();
        var path = Path.Combine(scratch.Path, "export.txt");
        await Assert.ThrowsAsync<IOException>(() => AtomicFile.WriteAsync(path, async stream =>
        {
            await TranscriptExport.WriteAsync(stream, "--> 96");
            await File.WriteAllTextAsync(path, "other writer");
        }));
        Assert.AreEqual("other writer", await File.ReadAllTextAsync(path));
        CollectionAssert.AreEqual(new[] { path }, Directory.GetFileSystemEntries(scratch.Path));
    }
}
