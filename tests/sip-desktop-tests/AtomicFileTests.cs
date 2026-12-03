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
    [OSCondition(OperatingSystems.Windows)]
    [SupportedOSPlatform("windows")]
    public async Task WindowsReadersAlwaysSeeACompleteOldOrNewFile()
    {
        using var scratch = new ScratchDirectory();
        var path = Path.Combine(scratch.Path, "existing.txt");
        var first = new string('a', 8192);
        var second = new string('b', 16384);
        await File.WriteAllTextAsync(path, first);
        var originalAcl = new FileInfo(path).GetAccessControl();

        static StreamReader OpenReader(string path) =>
            new(new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete));

        using var original = OpenReader(path);
        using var stop = new CancellationTokenSource();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reader = Task.Run(() =>
        {
            do
            {
                using var snapshot = OpenReader(path);
                var text = snapshot.ReadToEnd();
                Assert.IsTrue(text == first || text == second, "A reader saw an incomplete export.");
                started.TrySetResult();
            } while (!stop.IsCancellationRequested);
        });
        try
        {
            await await Task.WhenAny(started.Task, reader);
            for (var i = 0; i < 41; i++)
            {
                await AtomicFile.WriteAsync(path, stream => TranscriptExport.WriteAsync(stream,
                    i % 2 == 0 ? second : first, includeCredentials: true));
            }
        }
        finally
        {
            stop.Cancel();
            await reader;
        }
        Assert.AreEqual(first, original.ReadToEnd());
        Assert.AreEqual(second, await File.ReadAllTextAsync(path));
        AssertSameDacl(originalAcl, new FileInfo(path).GetAccessControl());
    }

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
        await File.WriteAllTextAsync(file.FullName + ":metadata", "destination stream");

        // A distinct explicit ACE makes a replacement that just keeps the temp ACL detectable.
        var destinationAcl = file.GetAccessControl();
        destinationAcl.SetAccessRuleProtection(protectDestination, preserveInheritance: false);
        destinationAcl.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
            FileSystemRights.Read, AccessControlType.Allow));
        file.SetAccessControl(destinationAcl);
        var expected = file.GetAccessControl();
        Assert.AreEqual(!protectDestination, file.GetAccessControl().GetAccessRules(false, true, typeof(SecurityIdentifier))
            .Cast<FileSystemAccessRule>().Any(rule => rule.IdentityReference.Equals(everyone)));
        await AtomicFile.WriteAsync(file.FullName, stream =>
        {
            AssertPrivate(((FileStream)stream).GetAccessControl(), user);
            return SettingsStore.ExportAsync(stream, SessionTestData.SampleFields(), includeCredentials: true);
        });
        AssertSameDacl(expected, file.GetAccessControl());
        Assert.AreEqual("destination stream", await File.ReadAllTextAsync(file.FullName + ":metadata"));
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

    [SupportedOSPlatform("windows")]
    private static void AssertSameDacl(FileSecurity expected, FileSecurity actual)
    {
        Assert.AreEqual(expected.AreAccessRulesProtected, actual.AreAccessRulesProtected);
        var expectedRules = expected.GetAccessRules(true, true, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>()
            .Select(rule => (rule.IdentityReference.Value, rule.FileSystemRights, rule.AccessControlType,
                rule.IsInherited, rule.InheritanceFlags, rule.PropagationFlags)).ToArray();
        var actualRules = actual.GetAccessRules(true, true, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>()
            .Select(rule => (rule.IdentityReference.Value, rule.FileSystemRights, rule.AccessControlType,
                rule.IsInherited, rule.InheritanceFlags, rule.PropagationFlags)).ToArray();
        CollectionAssert.AreEqual(expectedRules, actualRules);
    }

    [TestMethod]
    [OSCondition(OperatingSystems.Windows)]
    [SupportedOSPlatform("windows")]
    public async Task WindowsStagedContentsStayPrivateUntilPublication()
    {
        using var scratch = new ScratchDirectory();
        using var identity = WindowsIdentity.GetCurrent();
        var destination = new FileInfo(Path.Combine(scratch.Path, "existing.txt"));
        await File.WriteAllTextAsync(destination.FullName, "original");
        var acl = destination.GetAccessControl();
        acl.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.WorldSid, null),
            FileSystemRights.Read, AccessControlType.Allow));
        destination.SetAccessControl(acl);
        var expected = destination.GetAccessControl();
        var checkedBeforePublication = false;

        await AtomicFile.WriteAsync(destination.FullName,
            stream => TranscriptExport.WriteAsync(stream, "new export", includeCredentials: true),
            beforeWindowsPublication: () =>
            {
                Assert.AreEqual("original", File.ReadAllText(destination.FullName));
                foreach (var file in new DirectoryInfo(scratch.Path).EnumerateFiles())
                {
                    if (file.FullName != destination.FullName)
                    {
                        AssertPrivate(file.GetAccessControl(), identity.User!);
                    }
                }
                checkedBeforePublication = true;
            });

        Assert.IsTrue(checkedBeforePublication);
        Assert.AreEqual("new export", await File.ReadAllTextAsync(destination.FullName));
        AssertSameDacl(expected, destination.GetAccessControl());
        CollectionAssert.AreEqual(new[] { destination.FullName }, Directory.GetFileSystemEntries(scratch.Path));
    }

    [TestMethod]
    [DataRow("removed")]
    [DataRow("replaced")]
    [DataRow("DACL changed")]
    [OSCondition(OperatingSystems.Windows)]
    [SupportedOSPlatform("windows")]
    public async Task WindowsPublicationRejectsDestinationChangesDuringStaging(string change)
    {
        using var scratch = new ScratchDirectory();
        var destination = new FileInfo(Path.Combine(scratch.Path, "existing.txt"));
        await File.WriteAllTextAsync(destination.FullName, "original");
        FileSecurity? expectedAcl = null;
        var expectedText = "original";

        var failure = await Assert.ThrowsAsync<IOException>(() => AtomicFile.WriteAsync(destination.FullName,
            stream => TranscriptExport.WriteAsync(stream, "new export", includeCredentials: true),
            beforeWindowsPublication: () =>
            {
                if (change == "removed")
                {
                    File.Delete(destination.FullName);
                    return;
                }
                if (change == "replaced")
                {
                    expectedText = "another writer";
                    var replacement = Path.Combine(scratch.Path, "replacement.txt");
                    File.WriteAllText(replacement, expectedText);
                    File.Replace(replacement, destination.FullName, destinationBackupFileName: null);
                }
                else
                {
                    var acl = destination.GetAccessControl();
                    acl.SetAccessRuleProtection(isProtected: true, preserveInheritance: true);
                    destination.SetAccessControl(acl);
                }
                expectedAcl = destination.GetAccessControl();
            }));

        StringAssert.Contains(failure.Message, "destination changed");
        if (change == "removed")
        {
            Assert.IsEmpty(Directory.GetFileSystemEntries(scratch.Path));
        }
        else
        {
            Assert.AreEqual(expectedText, await File.ReadAllTextAsync(destination.FullName));
            AssertSameDacl(expectedAcl!, destination.GetAccessControl());
            CollectionAssert.AreEqual(new[] { destination.FullName }, Directory.GetFileSystemEntries(scratch.Path));
        }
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
        var expected = file.GetAccessControl();
        var writeCompleted = false;
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => AtomicFile.WriteAsync(file.FullName, async stream =>
        {
            await TranscriptExport.WriteAsync(stream, "--> 96");
            // A changed temporary DACL must stop publication before replacement.
            var temporary = new DirectoryInfo(scratch.Path).GetFiles("*.tmp").Single();
            var restricted = temporary.GetAccessControl();
            restricted.AddAccessRule(new FileSystemAccessRule(identity.User!, FileSystemRights.ChangePermissions, AccessControlType.Deny));
            temporary.SetAccessControl(restricted);
            writeCompleted = true;
        }));
        Assert.IsTrue(writeCompleted);
        AssertSameDacl(expected, file.GetAccessControl());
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
