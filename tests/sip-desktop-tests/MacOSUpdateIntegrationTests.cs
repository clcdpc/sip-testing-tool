using System.Diagnostics;
using System.Globalization;
using System.IO.Compression;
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
            await fixture.VerifyInstalledSignatureAsync();
            Assert.IsEmpty(Directory.GetDirectories(fixture.Folder, ".sip-update-*"));
        }
        finally { await fixture.QuitIfRunningAsync(); }
    }

    [TestMethod]
    [DataRow("version", "application version")]
    [DataRow("architecture", "wrong architecture")]
    [DataRow("identifier", "bundle identifier")]
    [DataRow("signature", "bundle signature")]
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
        if (failure is "identifier" or "signature")
        {
            File.Copy(archive, badZip);
            archive = badZip;
            using var zip = ZipFile.Open(archive, ZipArchiveMode.Update);
            var entry = zip.GetEntry(MacOSUpdateBundle.ArchiveBundleName + "/Contents/" + (failure == "identifier" ? "Info.plist" : "Resources/app.icns"))!;
            using var content = entry.Open();
            if (failure == "identifier")
            {
                using var reader = new StreamReader(content, leaveOpen: true);
                var plist = reader.ReadToEnd().Replace("org.clcohio.siptestingtool", "org.example.incompatibleapp", StringComparison.Ordinal);
                content.SetLength(0);
                using var writer = new StreamWriter(content, leaveOpen: true);
                writer.Write(plist);
            }
            else { content.WriteByte(0xff); }
        }
        var hash = failure == "checksum" ? new string('0', 64) : await HashAsync(archive);
        var error = await Assert.ThrowsAsync<InvalidDataException>(() => MacOSUpdateInstaller.PrepareAsync(fixture.App, archive, hash,
            version, architecture, Environment.ProcessId, fixture.Log, CancellationToken.None));
        StringAssert.Contains(error.Message, diagnostic);
        Assert.IsTrue(File.Exists(Path.Combine(fixture.App, Obsolete)));
        Assert.IsEmpty(Directory.GetDirectories(fixture.Folder, ".sip-update-*"));
        await fixture.VerifyInstalledSignatureAsync();
    }

    [TestMethod]
    public async Task MissingArchivesCancellationAndReadOnlyLocationsLeaveTheAppInPlace()
    {
        using var fixture = new Fixture();
        await fixture.UnpackOldAsync();
        Task<Process> Prepare(string archive, CancellationToken token) => MacOSUpdateInstaller.PrepareAsync(fixture.App, archive,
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
    [DataRow(true)]
    [DataRow(false)]
    public async Task HelperRefusesAnActiveInstanceOrRestoresTheOldBundleAfterAFailedMove(bool anotherInstance)
    {
        using var fixture = new Fixture();
        await fixture.UnpackOldAsync();
        fixture.CreateTestPreferences();
        var parentInfo = new ProcessStartInfo("/bin/cat") { RedirectStandardInput = true, UseShellExecute = false };
        using var parent = Process.Start(parentInfo)!;
        try
        {
            if (anotherInstance)
            {
                await RunAsync("/usr/bin/open", "-n", fixture.App);
                using var running = await fixture.WaitForAppAsync();
            }
            using var helper = await fixture.PrepareAsync(parent.Id);
            var workspace = Directory.GetDirectories(fixture.Folder, ".sip-update-*").Single();
            var replacement = Path.Combine(workspace, "replacement");
            if (!anotherInstance) { File.SetUnixFileMode(replacement, UnixFileMode.UserRead | UnixFileMode.UserExecute); }
            try
            {
                parent.StandardInput.Close();
                await parent.WaitForExitAsync().WaitAsync(Deadline);
                Assert.AreEqual(0, parent.ExitCode);
                var log = await fixture.ExpectHelperExitAsync(helper, 1);
                StringAssert.Contains(log, anotherInstance ? "Another instance" : "Restored the previous application");
                if (!anotherInstance)
                {
                    StringAssert.Contains(log, "Could not move the verified bundle into place");
                    using var restored = await fixture.WaitForAppAsync();
                }
            }
            finally
            {
                if (Directory.Exists(replacement)) { File.SetUnixFileMode(replacement, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute); }
            }
            Assert.IsTrue(File.Exists(Path.Combine(fixture.App, Obsolete)));
            await fixture.VerifyInstalledSignatureAsync();
        }
        finally
        {
            parent.StandardInput.Close();
            await fixture.QuitIfRunningAsync();
        }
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
            await RunAsync("/usr/bin/ditto", "-x", "-k", oldArchive, Folder);
            Directory.Move(Path.Combine(Folder, MacOSUpdateBundle.ArchiveBundleName), App);
        }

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

        internal async Task<Process> PrepareAsync(int pid) => await MacOSUpdateInstaller.PrepareAsync(App, Archive, await HashAsync(Archive),
            Version, RuntimeInformation.ProcessArchitecture, pid, Log, CancellationToken.None);

        internal Task VerifyInstalledSignatureAsync() => RunAsync("/usr/bin/codesign", "--verify", "--deep", "--strict", App);

        internal async Task<string> ExpectHelperExitAsync(Process helper, int expected)
        {
            await helper.WaitForExitAsync().WaitAsync(Deadline);
            var log = File.ReadAllText(Log);
            Assert.AreEqual(expected, helper.ExitCode, log);
            return log;
        }

        private async Task<int?> FindAppPidAsync()
        {
            var (exit, output) = await CommandAsync("/usr/sbin/lsof", "-nP", "-w", "-a", "-d", "txt", "-F", "p", "--", Path.Combine(App, Exe));
            if (exit == 1 && output.Length == 0) { return null; }
            Assert.AreEqual(0, exit, output);
            var pid = output.Split('\n').Single(field => field.StartsWith('p'));
            return int.Parse(pid[1..], CultureInfo.InvariantCulture);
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
