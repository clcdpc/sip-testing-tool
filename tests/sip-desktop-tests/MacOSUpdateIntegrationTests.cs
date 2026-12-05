using System.Diagnostics;
using System.Globalization;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using Clc.Sip.Desktop.Services;
using Clc.Sip.Desktop.Tests.TestSupport;

namespace Clc.Sip.Desktop.Tests;

[TestClass]
[TestCategory("MacOSUpdateIntegration")]
[SupportedOSPlatform("macos")]
public sealed class MacOSUpdateIntegrationTests
{
    private const string Exe = "Contents/MacOS/sip-testing-tool";
    private const string Assembly = "Contents/Resources/sip-testing-tool.dll";
    private const string UpdateHelper = "Contents/MacOS/" + MacOSUpdateBundle.UpdateHelper;
    private const string Obsolete = "Contents/Resources/obsolete.txt";
    private const string Preferences = """{"checkUpdatesOnStartup":false,"connectOnStartup":false,"darkTheme":true}""";
    private static readonly TimeSpan Deadline = TimeSpan.FromSeconds(45);

    [TestMethod]
    public async Task PublishedBundleReplacesTheOldAppAndRelaunchesAtTheSamePath()
    {
        using var fixture = new Fixture();
        await fixture.UnpackOldAsync();
        var preferences = fixture.CreateTestPreferences();
        var neighbor = Path.Combine(fixture.Folder, "neighbor.txt");
        File.WriteAllText(neighbor, "keep this");
        using (var packagedAssembly = new PEReader(File.OpenRead(Path.Combine(fixture.App, Assembly))))
        {
            var metadata = packagedAssembly.GetMetadataReader();
            Assert.IsTrue(metadata.ManifestResources.Any(handle =>
                metadata.GetString(metadata.GetManifestResource(handle).Name) == "InstallMacUpdate.sh"));
        }
        Assert.AreEqual(fixture.App, MacOSUpdateBundle.FindInstalledBundle(Path.Combine(fixture.App, "Contents/Resources/sip-testing-tool")));
        Assert.AreEqual(fixture.App, MacOSUpdateBundle.FindInstalledBundle(Path.Combine(fixture.App, "Contents/Frameworks/sip-testing-tool")));

        try
        {
            await RunAsync("/usr/bin/open", "-n", fixture.App);
            using var original = await fixture.WaitForAppAsync();
            using var helper = await fixture.PrepareAsync(original.Id);
            Assert.IsFalse(helper.HasExited);
            Assert.IsTrue(File.Exists(Path.Combine(fixture.App, Obsolete)), "The helper must wait for the old app to quit.");
            await QuitAsync(original);
            await fixture.ExpectHelperExitAsync(helper, 0);
            using var updated = await fixture.WaitForAppAsync();
            Assert.AreNotEqual(original.Id, updated.Id);
            Assert.IsFalse(File.Exists(Path.Combine(fixture.App, Obsolete)));
            Assert.IsFalse(File.Exists(Path.Combine(fixture.App, "Contents/MacOS/obsolete.txt")));
            StringAssert.StartsWith(FileVersionInfo.GetVersionInfo(Path.Combine(fixture.App, Assembly)).ProductVersion!, fixture.Version.Value);
            Assert.AreEqual("../Resources/sip-testing-tool.dll", new FileInfo(Path.Combine(fixture.App, "Contents/MacOS/sip-testing-tool.dll")).LinkTarget);
            Assert.AreEqual("../Frameworks/libhostfxr.dylib", new FileInfo(Path.Combine(fixture.App, "Contents/Resources/libhostfxr.dylib")).LinkTarget);
            Assert.IsTrue(File.GetUnixFileMode(Path.Combine(fixture.App, Exe)).HasFlag(UnixFileMode.UserExecute));
            Assert.AreEqual("keep this", File.ReadAllText(neighbor));
            Assert.AreEqual(Preferences, File.ReadAllText(preferences));
            await fixture.VerifySignatureAsync();
            Assert.IsEmpty(Directory.GetDirectories(fixture.Folder, ".sip-update-*"));
            await RunAsync("/bin/bash", "-c", "exec \"$1\" lock <\"$2\"", "verify-lock",
                Path.Combine(fixture.App, UpdateHelper), Path.Combine(fixture.Folder, ".sip-update.lock"));
        }
        finally { await fixture.QuitIfRunningAsync(); }
    }

    [TestMethod]
    public async Task PackagedApplicationHandsOffItsOwnRestartAndRelaunches()
    {
        using var fixture = new Fixture();
        await fixture.UnpackOldAsync();
        var preferences = fixture.CreateTestPreferences();
        var report = Path.Combine(fixture.Folder, "application exit.txt");
        try
        {
            await RunAsync("/usr/bin/open", "-n", fixture.App, "--args", fixture.Archive, report);
            var watch = Stopwatch.StartNew();
            var exit = "";
            while (watch.Elapsed < Deadline)
            {
                if (File.Exists(report)) { exit = await File.ReadAllTextAsync(report); }
                Assert.IsFalse(exit.StartsWith("Update failed:", StringComparison.Ordinal), exit);
                if (exit.Length != 0 && !File.Exists(Path.Combine(fixture.App, Obsolete))
                    && Directory.GetDirectories(fixture.Folder, ".sip-update-*").Length == 0) { break; }
                await Task.Delay(250);
            }
            StringAssert.EndsWith(exit, ":0", "The original app must exit through the Avalonia lifetime.");
            var originalPid = int.Parse(exit.Split(':')[0], CultureInfo.InvariantCulture);
            Assert.IsFalse(File.Exists(Path.Combine(fixture.App, Obsolete)));
            Assert.IsEmpty(Directory.GetDirectories(fixture.Folder, ".sip-update-*"));
            using var updated = await fixture.WaitForAppAsync();
            Assert.AreNotEqual(originalPid, updated.Id);
            StringAssert.StartsWith(FileVersionInfo.GetVersionInfo(Path.Combine(fixture.App, Assembly)).ProductVersion!, fixture.Version.Value);
            await fixture.VerifySignatureAsync();
            var saved = await new SettingsStore(preferences).LoadAsync();
            Assert.IsTrue(saved.DarkTheme);
            Assert.IsFalse(saved.CheckUpdatesOnStartup || saved.ConnectOnStartup);
        }
        finally { await fixture.QuitIfRunningAsync(); }
    }

    [TestMethod]
    [DataRow("version", "application version")]
    [DataRow("architecture", "wrong architecture")]
    [DataRow("identifier", "bundle identifier")]
    [DataRow("signature", "bundle signature")]
    [DataRow("missing-helper", "required file or symbolic link for sip-update-files")]
    [DataRow("helper-permissions", "sip-update-files is missing its executable permission")]
    [DataRow("helper-architecture", "sip-update-files has the wrong architecture")]
    [DataRow("checksum", "verified checksum")]
    [DataRow("corrupt", "Central Directory")]
    public async Task InvalidStagingLeavesTheSignedInstallationUntouched(string failure, string diagnostic)
    {
        using var fixture = new Fixture();
        await fixture.UnpackOldAsync();
        var badZip = Path.Combine(fixture.Folder, "invalid.zip");
        var version = fixture.Version;
        var architecture = RuntimeInformation.ProcessArchitecture;
        var archive = fixture.Archive;
        if (failure == "version") { version = ReleaseVersion.Parse(version.NumericValue + "-beta.999"); }
        if (failure == "architecture") { architecture = architecture == Architecture.Arm64 ? Architecture.X64 : Architecture.Arm64; }
        if (failure == "corrupt") { File.WriteAllText(archive = badZip, "invalid ZIP"); }
        if (failure is "identifier" or "signature" or "missing-helper" or "helper-permissions" or "helper-architecture")
        {
            var modified = Path.Combine(fixture.Folder, "modified archive contents");
            await RunAsync("/usr/bin/ditto", "-x", "-k", archive, modified);
            var app = Path.Combine(modified, MacOSUpdateBundle.ArchiveBundleName);
            var helper = Path.Combine(app, UpdateHelper);
            switch (failure)
            {
                case "identifier":
                    var plist = Path.Combine(app, "Contents/Info.plist");
                    File.WriteAllText(plist, File.ReadAllText(plist).Replace("org.clcohio.siptestingtool", "org.example.incompatibleapp", StringComparison.Ordinal));
                    break;
                case "signature":
                    using (var icon = File.OpenWrite(Path.Combine(app, "Contents/Resources/app.icns"))) { icon.WriteByte(0xff); }
                    break;
                case "missing-helper":
                    File.Delete(helper);
                    await RunAsync("/usr/bin/codesign", "--force", "--sign", "-", "--timestamp=none", app);
                    await fixture.VerifySignatureAsync(app);
                    break;
                case "helper-permissions":
                    File.SetUnixFileMode(helper, File.GetUnixFileMode(helper) & ~UnixFileMode.UserExecute);
                    break;
                case "helper-architecture":
                    using (var binary = File.OpenWrite(helper))
                    {
                        binary.Position = 4;
                        binary.WriteByte(architecture == Architecture.Arm64 ? (byte)0x07 : (byte)0x0c);
                    }
                    break;
            }
            await RunAsync("/usr/bin/ditto", "-c", "-k", "--sequesterRsrc", "--keepParent", app, badZip);
            archive = badZip;
        }
        var hash = failure == "checksum" ? new string('0', 64) : await HashAsync(archive);
        var error = await Assert.ThrowsAsync<InvalidDataException>(() => MacOSUpdateInstaller.PrepareAsync(fixture.Installation, archive, hash,
            version, architecture, Environment.ProcessId, fixture.Log, CancellationToken.None));
        StringAssert.Contains(error.Message, diagnostic);
        Assert.IsTrue(File.Exists(Path.Combine(fixture.App, Obsolete)));
        Assert.IsEmpty(Directory.GetDirectories(fixture.Folder, ".sip-update-*"));
        await fixture.VerifySignatureAsync();
    }

    [TestMethod]
    public async Task ExtractionUsesThePrivateArchiveWhenTheDownloadIsReplaced()
    {
        using var fixture = new Fixture();
        var download = Path.Combine(fixture.Folder, "downloaded.zip");
        File.Copy(fixture.Archive, download);
        var hash = await HashAsync(download);
        var workspace = Directory.CreateDirectory(Path.Combine(fixture.Folder, "private staging"),
            UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute).FullName;
        await MacOSUpdateInstaller.CopyArchiveAsync(download, workspace, CancellationToken.None);
        var otherFile = Path.Combine(fixture.Folder, "other download.zip");
        File.WriteAllText(otherFile, "A different file at the original download path.");
        File.Move(otherFile, download, overwrite: true);

        var extracted = await MacOSUpdateInstaller.VerifyAndExtractAsync(workspace, hash, fixture.Version,
            RuntimeInformation.ProcessArchitecture, CancellationToken.None);
        StringAssert.StartsWith(FileVersionInfo.GetVersionInfo(Path.Combine(extracted, Assembly)).ProductVersion!, fixture.Version.Value);
        await fixture.VerifySignatureAsync(extracted);
    }

    [TestMethod]
    public async Task MissingArchivesCancellationAndReadOnlyLocationsLeaveTheAppInPlace()
    {
        using var fixture = new Fixture();
        await fixture.UnpackOldAsync();
        Task<Process> Prepare(string archive, CancellationToken token) => MacOSUpdateInstaller.PrepareAsync(fixture.Installation, archive,
            new string('0', 64), fixture.Version, RuntimeInformation.ProcessArchitecture, Environment.ProcessId, fixture.Log, token);

        await Assert.ThrowsAsync<FileNotFoundException>(() => Prepare(Path.Combine(fixture.Folder, "missing.zip"), CancellationToken.None));
        await Assert.ThrowsAsync<OperationCanceledException>(() => Prepare(fixture.Archive, new CancellationToken(true)));
        var mode = File.GetUnixFileMode(fixture.Folder);
        try
        {
            File.SetUnixFileMode(fixture.Folder, mode & ~UnixFileMode.UserWrite);
            var error = await Assert.ThrowsAsync<IOException>(() => Prepare(fixture.Archive, CancellationToken.None));
            StringAssert.Contains(error.Message, "Move the app in Finder");
        }
        finally { File.SetUnixFileMode(fixture.Folder, mode); }
        Assert.IsTrue(File.Exists(Path.Combine(fixture.App, Obsolete)));
        Assert.IsEmpty(Directory.GetDirectories(fixture.Folder, ".sip-update-*"));
    }

    [TestMethod]
    [DataRow(false, false)]
    [DataRow(false, true)]
    [DataRow(true, true)]
    public async Task OriginalBundleIdentityProtectsMovedAndReplacementApps(bool afterHandoff, bool installAnotherCopy)
    {
        using var fixture = new Fixture();
        await fixture.UnpackOldAsync();
        fixture.CreateTestPreferences();
        using var parent = StartWaitingParent();
        using var helper = afterHandoff ? await fixture.PrepareAsync(parent.Id) : null;
        var movedApp = Path.Combine(fixture.Folder, "Moved original.app");
        try
        {
            Directory.Move(fixture.App, movedApp);
            if (installAnotherCopy) { await fixture.UnpackAsync(fixture.Archive); }
            var otherCopy = MacOSUpdateInstaller.CaptureInstalledBundle(Path.Combine(fixture.App, Exe));
            Assert.AreEqual(installAnotherCopy, otherCopy != null);

            if (helper == null)
            {
                var error = await Assert.ThrowsAsync<InvalidDataException>(() => fixture.PrepareAsync(parent.Id));
                StringAssert.Contains(error.Message, "Reopen the intended installed app in Finder");
            }
            else
            {
                await ExitWaitingParentAsync(parent);
                var log = await fixture.ExpectHelperExitAsync(helper, 1);
                StringAssert.Contains(log, "Reopen the intended installed app in Finder");
            }

            Assert.AreEqual(otherCopy, MacOSUpdateInstaller.CaptureInstalledBundle(Path.Combine(fixture.App, Exe)));
            Assert.AreEqual(fixture.Installation.Identity, Fixture.Identify(movedApp).Identity);
            Assert.IsTrue(File.Exists(Path.Combine(movedApp, Obsolete)));
            await fixture.VerifySignatureAsync(movedApp);
            if (installAnotherCopy) { await fixture.VerifySignatureAsync(); }
            Assert.IsEmpty(Directory.GetDirectories(fixture.Folder, ".sip-update-*"));
        }
        finally
        {
            parent.StandardInput.Close();
            await fixture.QuitIfRunningAsync();
        }
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task InPlaceUpgradeInvalidatesTheOriginalBundleSnapshot(bool afterHandoff)
    {
        using var fixture = new Fixture();
        await fixture.UnpackOldAsync();
        fixture.CreateTestPreferences();
        using var parent = StartWaitingParent();
        using var helper = afterHandoff ? await fixture.PrepareAsync(parent.Id) : null;
        const string guidance = "Reopen the intended installed app in Finder";
        try
        {
            var newerApp = Path.Combine(fixture.Folder, "In-place upgrade.app");
            await fixture.UnpackAsync(fixture.Archive, newerApp);
            var contents = Path.Combine(fixture.App, "Contents");
            Directory.Move(contents, Path.Combine(fixture.Folder, "Previous Contents"));
            Directory.Move(Path.Combine(newerApp, "Contents"), contents);
            var upgraded = Fixture.Identify(fixture.App);
            Assert.AreEqual(fixture.Installation.Identity, upgraded.Identity);
            Assert.AreNotEqual(fixture.Installation.AssemblyHash, upgraded.AssemblyHash);

            if (helper is null)
            {
                var error = await Assert.ThrowsAsync<InvalidDataException>(() => fixture.PrepareAsync(parent.Id));
                StringAssert.Contains(error.Message, guidance);
            }
            else
            {
                await ExitWaitingParentAsync(parent);
                StringAssert.Contains(await fixture.ExpectHelperExitAsync(helper, 1), guidance);
            }

            Assert.AreEqual(upgraded, Fixture.Identify(fixture.App));
            await fixture.VerifySignatureAsync();
            Assert.IsEmpty(Directory.GetDirectories(fixture.Folder, ".sip-update-*"));
        }
        finally
        {
            parent.StandardInput.Close();
            await fixture.QuitIfRunningAsync();
        }
    }

    [TestMethod]
    public async Task ChangedStagedBundleIsRetainedAndTheOriginalStaysInstalled()
    {
        using var fixture = new Fixture();
        await fixture.UnpackOldAsync();
        fixture.CreateTestPreferences();
        using var parent = StartWaitingParent();
        try
        {
            using var helper = await fixture.PrepareAsync(parent.Id);
            var workspace = Directory.GetDirectories(Path.GetDirectoryName(fixture.Installation.Path)!, ".sip-update-*").Single();
            var staged = fixture.ReplacementAt(workspace);
            var verified = Path.Combine(fixture.Folder, "Moved verified update.app");
            Directory.Move(staged, verified);
            await fixture.UnpackAsync(fixture.Archive, staged);
            var otherCopy = Fixture.Identify(staged);

            await ExitWaitingParentAsync(parent);
            var log = await fixture.ExpectHelperExitAsync(helper, 1);
            StringAssert.Contains(log, "Changed staged application retained at: " + staged);
            Assert.AreEqual(otherCopy, Fixture.Identify(staged));
            Assert.AreEqual(fixture.Installation, Fixture.Identify(fixture.App));
            await fixture.VerifySignatureAsync();
        }
        finally
        {
            parent.StandardInput.Close();
            await fixture.QuitIfRunningAsync();
        }
    }

    [TestMethod]
    public async Task HelperDefersUpdateWhileAnotherUserRunsSIPTestingTool()
    {
        using var fixture = new Fixture();
        var (sudoExit, diagnostic) = await CommandAsync("/usr/bin/sudo", "-n", "-u", "nobody", "/usr/bin/true");
        if (sudoExit != 0 && Environment.GetEnvironmentVariable("GITHUB_ACTIONS") != "true")
        {
            Assert.Inconclusive("The cross-account test needs noninteractive sudo access to run its fixture as nobody.");
        }
        Assert.AreEqual(0, sudoExit, diagnostic);

        await fixture.UnpackOldAsync();
        fixture.CreateTestPreferences();
        var directory = Directory.CreateDirectory(Path.Combine("/private/tmp", "sip-update-process-" + Guid.NewGuid().ToString("N")));
        try
        {
            File.SetUnixFileMode(directory.FullName, UnixFileMode.UserRead | UnixFileMode.UserWrite |
                UnixFileMode.UserExecute | UnixFileMode.OtherExecute);
            var executable = Path.Combine(directory.FullName, MacOSUpdateBundle.Executable);
            File.Copy("/bin/cat", executable);
            File.SetUnixFileMode(executable, UnixFileMode.UserRead | UnixFileMode.UserExecute |
                UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
            var start = new ProcessStartInfo("/usr/bin/sudo")
            {
                UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true
            };
            foreach (var argument in new[] { "-n", "-u", "nobody", "--", executable }) { start.ArgumentList.Add(argument); }
            using var otherUser = Process.Start(start)!;
            try
            {
                await otherUser.StandardInput.WriteLineAsync("ready");
                Assert.AreEqual("ready", await otherUser.StandardOutput.ReadLineAsync().WaitAsync(Deadline));
                using var parent = StartWaitingParent();
                using var helper = await fixture.PrepareAsync(parent.Id);
                await ExitWaitingParentAsync(parent);
                var log = await fixture.ExpectHelperExitAsync(helper, 1);
                StringAssert.Contains(log, "Another login is running SIP Testing Tool.");
                Assert.AreEqual(fixture.Installation, Fixture.Identify(fixture.App));
                await fixture.VerifySignatureAsync();
            }
            finally
            {
                otherUser.StandardInput.Close();
                await otherUser.WaitForExitAsync().WaitAsync(Deadline);
            }
        }
        finally
        {
            directory.Delete(recursive: true);
            await fixture.QuitIfRunningAsync();
        }
    }

    [TestMethod]
    public async Task HelperRefusesToExchangeBundlesWhileTheOriginalIsRunning()
    {
        using var fixture = new Fixture();
        await fixture.UnpackOldAsync();
        fixture.CreateTestPreferences();
        using var parent = StartWaitingParent();
        try
        {
            await RunAsync("/usr/bin/open", "-n", fixture.App);
            using var running = await fixture.WaitForAppAsync();
            using var helper = await fixture.PrepareAsync(parent.Id);
            await ExitWaitingParentAsync(parent);
            var log = await fixture.ExpectHelperExitAsync(helper, 1);
            StringAssert.Contains(log, "Another instance");
            Assert.AreEqual(fixture.Installation, Fixture.Identify(fixture.App));
            await fixture.VerifySignatureAsync();
        }
        finally
        {
            parent.StandardInput.Close();
            await fixture.QuitIfRunningAsync();
        }
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task FailedAtomicExchangeLeavesTheSignedOriginalInPlace(bool unsupported)
    {
        using var fixture = new Fixture();
        await fixture.UnpackOldAsync();
        using var parent = StartWaitingParent();
        var (workspace, startInfo) = await fixture.StageAsync(parent.Id);
        var replacementDirectory = Path.GetDirectoryName(fixture.ReplacementAt(workspace))!;
        if (!unsupported) { File.SetUnixFileMode(replacementDirectory, UnixFileMode.UserRead | UnixFileMode.UserExecute); }
        try
        {
            // Simulate ENOTSUP independently of the test runner's filesystem.
            using var helper = unsupported ? StartWithExchangeFixture(startInfo, command =>
                "fail_exchange() { printf 'Operation not supported\\n' >&2; return 1; }\n" +
                command.Replace("\"$files\" swap \"$app\" \"$replacement\"", "fail_exchange", StringComparison.Ordinal))
                : Process.Start(startInfo)!;
            await ExitWaitingParentAsync(parent);
            var log = await fixture.ExpectHelperExitAsync(helper, 1);
            StringAssert.Contains(log, unsupported ? "Operation not supported" : "renamex_np(RENAME_SWAP)");
            StringAssert.Contains(log, "install the update manually");
            Assert.AreEqual(fixture.Installation, Fixture.Identify(fixture.App));
            await fixture.VerifySignatureAsync();
        }
        finally
        {
            if (Directory.Exists(replacementDirectory))
            {
                File.SetUnixFileMode(replacementDirectory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }
        }
    }

    [TestMethod]
    [DataRow("missing", "staged application executable")]
    [DataRow("permissions", "staged application executable")]
    [DataRow("helper-permissions", "staged macOS update helper")]
    [DataRow("signature", "staged application signature is invalid")]
    public async Task HelperRevalidatesTheStagedBundleBeforeExchange(string damage, string diagnostic)
    {
        using var fixture = new Fixture();
        await fixture.UnpackOldAsync();
        using var parent = StartWaitingParent();
        using var helper = await fixture.PrepareAsync(parent.Id);
        var workspace = Directory.GetDirectories(fixture.Folder, ".sip-update-*").Single();
        var staged = fixture.ReplacementAt(workspace);
        switch (damage)
        {
            case "missing":
                File.Delete(Path.Combine(staged, Exe));
                break;
            case "permissions":
                File.SetUnixFileMode(Path.Combine(staged, Exe), UnixFileMode.UserRead | UnixFileMode.UserWrite);
                break;
            case "helper-permissions":
                File.SetUnixFileMode(Path.Combine(staged, UpdateHelper), UnixFileMode.UserRead | UnixFileMode.UserWrite);
                break;
            case "signature":
                using (var icon = File.OpenWrite(Path.Combine(staged, "Contents/Resources/app.icns"))) { icon.WriteByte(0xff); }
                break;
        }

        await ExitWaitingParentAsync(parent);
        var log = await fixture.ExpectHelperExitAsync(helper, 1);
        StringAssert.Contains(log, diagnostic);
        Assert.AreEqual(fixture.Installation, Fixture.Identify(fixture.App));
        await fixture.VerifySignatureAsync();
        Assert.IsFalse(Directory.Exists(workspace));
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task RejectedRelaunchRestoresOrRetainsThePreviousSignedBundle(bool missingExecutable)
    {
        using var fixture = new Fixture();
        await fixture.UnpackOldAsync();
        var preferences = fixture.CreateTestPreferences();
        var neighbor = Path.Combine(fixture.Folder, "neighbor.txt");
        File.WriteAllText(neighbor, "keep this");
        using var parent = StartWaitingParent();
        try
        {
            var (workspace, startInfo) = await fixture.StageAsync(parent.Id);
            var stagedApp = fixture.ReplacementAt(workspace);
            var staged = Fixture.Identify(stagedApp);
            // Only change the installed fixture after the native exchange, so real open rejects its launch.
            using var helper = StartWithExchangeFixture(startInfo, command => command + (missingExecutable
                ? "\n/bin/rm -- \"$app/$executable\" 9<&-"
                : "\n/bin/chmod a-x \"$app/$executable\" 9<&-"));

            await ExitWaitingParentAsync(parent);
            var log = await fixture.ExpectHelperExitAsync(helper, 1);
            StringAssert.Contains(log, "Launch Services could not open the update.");
            if (missingExecutable)
            {
                // With no executable to check, lsof cannot establish that the replacement is idle.
                StringAssert.Contains(log, "Previous application retained at: " + stagedApp);
                Assert.AreEqual(fixture.Installation.Identity, Fixture.Identify(stagedApp).Identity);
                await fixture.VerifySignatureAsync(stagedApp);
                Assert.IsFalse(File.Exists(Path.Combine(fixture.App, Exe)));
                var (status, identity) = await CommandAsync("/usr/bin/stat", "-f", "%d:%i", fixture.App);
                Assert.AreEqual(0, status, identity);
                Assert.AreEqual(staged.Identity, identity.Trim());
                StringAssert.StartsWith(FileVersionInfo.GetVersionInfo(Path.Combine(fixture.App, Assembly)).ProductVersion!, fixture.Version.Value);
            }
            else
            {
                StringAssert.Contains(log, "Restored the previous application.");
                using var restored = await fixture.WaitForAppAsync();
                Assert.AreEqual(fixture.Installation, Fixture.Identify(fixture.App));
                await fixture.VerifySignatureAsync();
                Assert.IsEmpty(Directory.GetDirectories(fixture.Folder, ".sip-update-*"));
            }
            Assert.AreEqual("keep this", File.ReadAllText(neighbor));
            Assert.AreEqual(Preferences, File.ReadAllText(preferences));
        }
        finally
        {
            parent.StandardInput.Close();
            await fixture.QuitIfRunningAsync();
        }
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task InterruptedExchangeKeepsAnAppInstalledAndReleasesTheLock(bool afterExchange)
    {
        using var fixture = new Fixture();
        await fixture.UnpackOldAsync();
        fixture.CreateTestPreferences();
        using var parent = StartWaitingParent();
        var (workspace, startInfo) = await fixture.StageAsync(parent.Id);
        var stagedApp = fixture.ReplacementAt(workspace);
        var stagedIdentity = Fixture.Identify(stagedApp).Identity;
        const string pause = """
            : >"$workspace/paused"
            for ((seconds=0; seconds<120; seconds++)); do /bin/sleep 1 9<&-; done
            fail 'Test checkpoint timed out.'
            """;
        using var helper = StartWithExchangeFixture(startInfo, command => afterExchange ? $"{command}\n{pause}" : $"{pause}\n{command}");
        try
        {
            await ExitWaitingParentAsync(parent);
            var checkpoint = Path.Combine(workspace, "paused");
            var watch = Stopwatch.StartNew();
            while (!File.Exists(checkpoint) && !helper.HasExited && watch.Elapsed < Deadline)
            {
                await Task.Delay(100);
            }
            Assert.IsTrue(File.Exists(checkpoint), File.ReadAllText(fixture.Log));

            var installed = Fixture.Identify(fixture.App);
            var retainedIdentity = afterExchange ? fixture.Installation.Identity : stagedIdentity;
            Assert.AreEqual(afterExchange ? stagedIdentity : fixture.Installation.Identity, installed.Identity);
            Assert.AreEqual(retainedIdentity, Fixture.Identify(stagedApp).Identity);

            var lockFile = Path.Combine(fixture.Folder, ".sip-update.lock");
            var (status, lockIdentity) = await CommandAsync("/usr/bin/stat", "-f", "%d:%i", lockFile);
            Assert.AreEqual(0, status, lockIdentity);

            using var competingParent = StartWaitingParent();
            var competingLog = Path.Combine(fixture.Folder, "competing helper.log");
            using var competing = await fixture.PrepareAsync(competingParent.Id, installed, competingLog);
            await ExitWaitingParentAsync(competingParent);
            var log = await fixture.ExpectHelperExitAsync(competing, 1, competingLog);
            StringAssert.Contains(log, "Could not lock the update location");

            helper.Kill();
            await helper.WaitForExitAsync().WaitAsync(Deadline);
            Assert.AreEqual(installed, Fixture.Identify(fixture.App));
            Assert.AreEqual(retainedIdentity, Fixture.Identify(stagedApp).Identity);
            await fixture.VerifySignatureAsync();
            await fixture.VerifySignatureAsync(stagedApp);

            using var retryParent = StartWaitingParent();
            using var retry = await fixture.PrepareAsync(retryParent.Id, installed);
            await ExitWaitingParentAsync(retryParent);
            await fixture.ExpectHelperExitAsync(retry, 0);
            using var updated = await fixture.WaitForAppAsync();
            Assert.AreNotEqual(installed.Identity, Fixture.Identify(fixture.App).Identity);
            Assert.AreEqual(retainedIdentity, Fixture.Identify(stagedApp).Identity);
            CollectionAssert.AreEqual(new[] { workspace }, Directory.GetDirectories(Path.GetDirectoryName(workspace)!, ".sip-update-*"));
            var (retryStatus, retryLockIdentity) = await CommandAsync("/usr/bin/stat", "-f", "%d:%i", lockFile);
            Assert.AreEqual(0, retryStatus, retryLockIdentity);
            Assert.AreEqual(lockIdentity, retryLockIdentity);
        }
        finally
        {
            if (!helper.HasExited)
            {
                helper.Kill();
                await helper.WaitForExitAsync().WaitAsync(Deadline);
            }
            await fixture.QuitIfRunningAsync();
        }
    }

    private static Process StartWithExchangeFixture(ProcessStartInfo startInfo, Func<string, string> substitute)
    {
        var script = startInfo.ArgumentList[0];
        var lines = File.ReadAllLines(script);
        const string swap = "\"$files\" swap \"$app\" \"$replacement\" || ";
        var index = Enumerable.Range(0, lines.Length).Single(i => lines[i].StartsWith(swap, StringComparison.Ordinal));
        lines[index] = substitute(lines[index]);
        File.WriteAllLines(script, lines);
        return Process.Start(startInfo)!;
    }

    private static Process StartWaitingParent() => Process.Start(new ProcessStartInfo("/bin/cat")
        { RedirectStandardInput = true, UseShellExecute = false })!;

    private static async Task ExitWaitingParentAsync(Process parent)
    {
        parent.StandardInput.Close();
        await parent.WaitForExitAsync().WaitAsync(Deadline);
        Assert.AreEqual(0, parent.ExitCode);
    }

    private sealed class Fixture : IDisposable
    {
        private readonly ScratchDirectory scratch;
        private readonly string oldArchive;
        private string? preferences;
        internal string App { get; }
        internal string Folder { get; }
        internal string Archive { get; }
        internal ReleaseVersion Version { get; }
        internal MacOSUpdateInstaller.InstalledBundle Installation { get; private set; } = null!;
        internal string Log => Path.Combine(Folder, "native helper.log");

        internal Fixture()
        {
            var fixtures = Environment.GetEnvironmentVariable("SIP_MAC_UPDATE_FIXTURES");
            if (!OperatingSystem.IsMacOS() || string.IsNullOrEmpty(fixtures)) { Assert.Inconclusive("Run build/TestMacUpdate.ps1 on macOS to build native fixtures."); }
            oldArchive = Directory.GetFiles(Path.Combine(fixtures!, "old"), "*.zip").Single();
            Archive = Directory.GetFiles(Path.Combine(fixtures!, "new"), "*.zip").Single();
            Version = ReleaseVersion.Parse(Path.GetFileNameWithoutExtension(Archive).Split("_v", 2)[1]);
            scratch = new ScratchDirectory();
            Folder = Directory.CreateDirectory(Path.Combine(scratch.Path, "Renamed folder with ' and $ signs")).FullName;
            App = Path.Combine(Folder, "L'outil 漢字 SIP.app");
        }

        internal async Task UnpackOldAsync()
        {
            await UnpackAsync(oldArchive);
            Installation = Identify(App);
        }

        internal async Task UnpackAsync(string archive, string? app = null)
        {
            await RunAsync("/usr/bin/ditto", "-x", "-k", archive, Folder);
            Directory.Move(Path.Combine(Folder, MacOSUpdateBundle.ArchiveBundleName), app ?? App);
        }

        internal static MacOSUpdateInstaller.InstalledBundle Identify(string app) =>
            MacOSUpdateInstaller.CaptureInstalledBundle(Path.Combine(app, Exe))
                ?? throw new AssertFailedException("Could not identify the fixture app at " + app);

        internal string CreateTestPreferences()
        {
            var applicationData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData, Environment.SpecialFolderOption.DoNotVerify);
            Assert.IsTrue(Path.IsPathFullyQualified(applicationData));
            var folder = Directory.CreateDirectory(Path.Combine(applicationData, "Clc", "SipTestingTool")).FullName;
            var path = Path.Combine(folder, "settings.json");
            // Refuse to launch test apps with an existing user's connection and update settings.
            using var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write);
            preferences = path;
            using var writer = new StreamWriter(file);
            writer.Write(Preferences);
            return path;
        }

        internal async Task<Process> PrepareAsync(int pid, MacOSUpdateInstaller.InstalledBundle? installation = null, string? log = null) =>
            await MacOSUpdateInstaller.PrepareAsync(installation ?? Installation, Archive, await HashAsync(Archive),
                Version, RuntimeInformation.ProcessArchitecture, pid, log ?? Log, CancellationToken.None);

        internal async Task<(string Workspace, ProcessStartInfo StartInfo)> StageAsync(int pid) =>
            await MacOSUpdateInstaller.StageAsync(Installation, Archive, await HashAsync(Archive),
                Version, RuntimeInformation.ProcessArchitecture, pid, Log, CancellationToken.None);

        internal string ReplacementAt(string workspace) => Path.Combine(workspace, "replacement", Path.GetFileName(App));

        internal Task VerifySignatureAsync(string? app = null) => RunAsync("/usr/bin/codesign", "--verify", "--deep", "--strict", app ?? App);

        internal async Task<string> ExpectHelperExitAsync(Process helper, int expected, string? logPath = null)
        {
            await helper.WaitForExitAsync().WaitAsync(Deadline);
            var log = File.ReadAllText(logPath ?? Log);
            Assert.AreEqual(expected, helper.ExitCode, log);
            return log;
        }

        private async Task<int?> FindAppPidAsync()
        {
            if (!File.Exists(Path.Combine(App, Exe))) { return null; }
            var (exit, output) = await CommandAsync("/usr/sbin/lsof", "-nP", "-w", "-a", "-c", $"/^{MacOSUpdateBundle.Executable}$/",
                "-d", "txt", "-F", "p", "--", Path.Combine(App, Exe));
            if (exit == 1 && output.Length == 0) { return null; }
            Assert.AreEqual(0, exit, output);
            var pids = output.Split('\n').Where(field => field.StartsWith('p')).Distinct().ToArray();
            Assert.HasCount(1, pids, output);
            return int.Parse(pids[0][1..], CultureInfo.InvariantCulture);
        }

        internal async Task<Process> WaitForAppAsync()
        {
            var watch = Stopwatch.StartNew();
            while (watch.Elapsed < Deadline)
            {
                if (await FindAppPidAsync() is { } pid) { return Process.GetProcessById(pid); }
                await Task.Delay(250);
            }
            throw new AssertFailedException("Launch Services did not start the expected app path: " + App);
        }

        internal async Task QuitIfRunningAsync()
        {
            if (await FindAppPidAsync() is not { } pid) { return; }
            using var process = Process.GetProcessById(pid);
            await QuitAsync(process);
        }

        public void Dispose()
        {
            if (preferences != null) { File.Delete(preferences); }
            scratch.Dispose();
        }
    }

    private static async Task QuitAsync(Process process)
    {
        const string quit = """
            ObjC.import('AppKit');
            function run(args) {
                if (!$.NSRunningApplication.runningApplicationWithProcessIdentifier(Number(args[0])).terminate) {
                    throw new Error('Could not request a normal application quit');
                }
            }
            """;
        await RunAsync("/usr/bin/osascript", "-l", "JavaScript", "-e", quit, process.Id.ToString(CultureInfo.InvariantCulture));
        await process.WaitForExitAsync().WaitAsync(Deadline);
    }

    private static async Task<string> HashAsync(string path)
    {
        await using var stream = File.OpenRead(path);
        return Convert.ToHexString(await SHA256.HashDataAsync(stream));
    }

    private static async Task RunAsync(string file, params string[] arguments)
    {
        var (exit, output) = await CommandAsync(file, arguments);
        Assert.AreEqual(0, exit, output);
    }

    private static async Task<(int Exit, string Output)> CommandAsync(string file, params string[] arguments)
    {
        var info = new ProcessStartInfo(file) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var argument in arguments) { info.ArgumentList.Add(argument); }
        using var process = Process.Start(info)!;
        var output = process.StandardOutput.ReadToEndAsync();
        var errors = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync().WaitAsync(Deadline);
        return (process.ExitCode, (await output) + (await errors));
    }
}
