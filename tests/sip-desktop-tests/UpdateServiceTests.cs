using System.Net;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using Clc.Sip.Desktop.Services;
using Clc.Sip.Desktop.Tests.TestSupport;
using Octokit;
using StageKit.Runtime;
using StageKit.Updatum;

namespace Clc.Sip.Desktop.Tests;

[TestClass]
[TestCategory("Avalonia")]
public sealed class UpdateServiceTests
{
    [TestMethod]
    public void RepositoryUrlsAreValidatedAndLegacyDefaultIsMigrated()
    {
        Assert.AreEqual(UpdateService.DefaultRepositoryUrl, UpdateService.GetRepositoryUrl(" https://github.com/clcdpc/sip-testing-tool/ "));
        Assert.AreEqual(UpdateService.DefaultRepositoryUrl, UpdateService.GetRepositoryUrl(UpdateService.LegacyFeedUrl + "/"));
        Assert.AreEqual(UpdateService.DefaultRepositoryUrl, UpdateService.GetRepositoryUrl(UpdateService.DefaultRepositoryUrl + ".git/"));
        foreach (var invalid in new[] { "https://github.com/a/...git", "http://github.com/a/b", "https://example.test/a/b", "https://github.com/a", "https://github.com/a/b/releases", "https://user@github.com/a/b", "https://github.com/a/b?x=1", "file:///tmp/updates" })
        {
            Assert.Throws<ArgumentException>(() => UpdateService.GetRepositoryUrl(invalid));
        }
    }

    [TestMethod]
    public async Task SavedLegacyFeedMovesToGitHubWithoutChangingOtherPreferences()
    {
        using var scratch = new ScratchDirectory();
        var store = new SettingsStore(Path.Combine(scratch.Path, "settings.json"));
        await File.WriteAllTextAsync(store.FilePath, """{"updateFeedUrl":"https://siptool.clcohio.org/updates/desktop/","darkTheme":true,"checkUpdatesOnStartup":false}""");
        var preferences = await store.LoadAsync();
        Assert.AreEqual(UpdateService.DefaultRepositoryUrl, preferences.UpdateFeedUrl);
        Assert.IsTrue(preferences.DarkTheme);
        Assert.IsFalse(preferences.CheckUpdatesOnStartup);
        preferences.UpdateFeedUrl = "";
        await store.SaveAsync(preferences);
        Assert.AreEqual("", (await store.LoadAsync()).UpdateFeedUrl);
    }

    [TestMethod]
    [DataRow(null, false, false)]
    [DataRow("false", false, false)]
    [DataRow("TRUE", false, true)]
    [DataRow(null, true, true)]
    [DataRow("false", true, true)]
    public void ClickOnceIsDetectedFromActivationOrBuildMarker(string? activation, bool marker, bool expected)
        => Assert.AreEqual(expected, UpdateService.DetectClickOnce(activation, marker));

    [TestMethod]
    public async Task ClickOnceIgnoresUpdateOperationsWithoutPublishingStatus()
    {
        var updaterCalls = 0;
        var installerCalls = 0;
        var notifications = 0;
        using var updates = new UpdateService(_ =>
        {
            updaterCalls++;
            throw new InvalidOperationException();
        }, true, "3.0.1", (_, _, _) =>
        {
            installerCalls++;
            return Task.FromResult(true);
        }, isClickOnce: true);
        updates.StateChanged += () => notifications++;

        Assert.IsFalse(updates.CanCheckOnStartup);
        await updates.SetRepositoryAsync("invalid saved URL");
        Assert.AreEqual("", await updates.CheckAndDownloadAsync());
        await updates.SetRepositoryAsync(OtherRepository);
        Assert.AreEqual("", await updates.CheckAndDownloadAsync());
        await Assert.ThrowsAsync<InvalidOperationException>(() => updates.PrepareRestartAsync());

        Assert.AreEqual("", updates.State.Status);
        Assert.IsFalse(updates.IsReady || updates.State.IsBusy);
        Assert.AreEqual(0, updaterCalls);
        Assert.AreEqual(0, installerCalls);
        Assert.AreEqual(0, notifications);
    }

    [TestMethod]
    [DataRow("windows", Architecture.X64, "win-x64", ApplicationPackagingType.DotNetSingleFile, false, true)]
    [DataRow("windows", Architecture.Arm64, "win-arm64", ApplicationPackagingType.DotNetSingleFile, false, true)]
    [DataRow("windows", Architecture.Arm64, "win-arm64", ApplicationPackagingType.None, false, false)]
    [DataRow("linux", Architecture.X64, "linux-x64", ApplicationPackagingType.LinuxAppImage, false, true)]
    [DataRow("linux", Architecture.Arm64, "linux-arm64", ApplicationPackagingType.LinuxAppImage, false, true)]
    [DataRow("linux", Architecture.Arm64, "linux-arm64", ApplicationPackagingType.None, false, false)]
    [DataRow("linux", Architecture.Arm, "linux-arm", ApplicationPackagingType.LinuxAppImage, false, false)]
    [DataRow("osx", Architecture.Arm64, "osx-arm64", ApplicationPackagingType.None, true, true)]
    [DataRow("osx", Architecture.X64, "osx-x64", ApplicationPackagingType.None, true, true)]
    [DataRow("osx", Architecture.Arm64, "osx-arm64", ApplicationPackagingType.None, false, false)]
    [DataRow("osx", Architecture.X86, "osx-x86", ApplicationPackagingType.None, true, false)]
    public void UpdateEligibilityFollowsTheRunningArchitectureAndPackage(string os, Architecture architecture, string expected,
        ApplicationPackagingType packaging, bool hasMacBundle, bool supported)
    {
        var rid = UpdateService.GetRuntimeFolder(OSPlatform.Create(os.ToUpperInvariant()), architecture);
        Assert.AreEqual(expected, rid);
        Assert.AreEqual(supported, UpdateService.SupportsDistribution(rid, packaging, hasMacBundle));
    }

    [TestMethod]
    [DataRow("0.0.0-dev")]
    [DataRow("0.0.0-dev+0123456789abcdef0123456789abcdef01234567")]
    public async Task DevelopmentBuildsDoNotRequestUpdatesOrRestart(string version)
    {
        using var fixture = new UpdateFixture(currentVersion: version);
        using var updates = fixture.CreateService();
        Assert.IsFalse(updates.CanCheckOnStartup);
        Assert.AreEqual("Updates are disabled for development builds.", await updates.CheckAndDownloadAsync());
        Assert.IsFalse(updates.IsReady);
        Assert.IsNull(fixture.Manager);
        Assert.AreEqual(0, fixture.DownloadCount);
        await Assert.ThrowsAsync<InvalidOperationException>(() => updates.PrepareRestartAsync());
    }

    [TestMethod]
    public async Task VerifiedGitHubDownloadBecomesReadyAndIsReusedUntilRestart()
    {
        using var fixture = new UpdateFixture();
        using var updates = fixture.CreateService();
        Assert.AreEqual("Update downloaded. Restart when you are ready.", await updates.CheckAndDownloadAsync());
        Assert.IsTrue(updates.IsReady);
        Assert.AreEqual(1, fixture.DownloadCount);
        Assert.AreEqual("Update downloaded. Restart when you are ready.", await updates.CheckAndDownloadAsync());
        Assert.AreEqual(1, fixture.DownloadCount);
        Assert.IsTrue(fixture.Manager!.RequireAssetChecksum);
        var extension = OperatingSystem.IsLinux() ? ".AppImage" : ".zip";
        Assert.AreEqual(extension, fixture.Manager.AssetExtensionFilter);
        Assert.AreEqual($"/SIP-Testing-Tool_{UpdateService.RuntimeFolder}_v99.0.0{extension}", fixture.DownloadUri!.AbsolutePath);
        if (!OperatingSystem.IsMacOS())
        {
            Assert.AreEqual(UpdatumWindowsExeType.SingleFileApp, fixture.Manager.InstallUpdateWindowsExeType);
            Assert.AreEqual(UpdatumSingleFileExecutableNameStrategy.CustomName, fixture.Manager.InstallUpdateSingleFileExecutableNameStrategy);
        }
    }

    [TestMethod]
    [DataRow("osx-arm64", "osx-x64", "2.1.2", "2.1.3")]
    [DataRow("osx-x64", "osx-arm64", "2.1.2", "2.1.3")]
    [DataRow("osx-arm64", "osx-x64", "2.1.2-beta.3", "2.1.4-beta.10")]
    [DataRow("osx-x64", "osx-arm64", "2.1.2-beta.3", "2.1.4-beta.10")]
    public async Task MacSelectsOnlyTheExactAssetForItsArchitectureAndChannel(string rid, string otherRid, string current, string expected)
    {
        using var fixture = new UpdateFixture(currentVersion: current, runtimeFolder: rid, releases:
        [
            new("3.0.0", Rid: otherRid),
            new("2.9.0", Rid: rid.ToUpperInvariant()),
            new("2.8.0", AssetVersion: "2.8.1"),
            new("2.1.4-beta.2", Prerelease: true),
            new("2.1.4-beta.10", Prerelease: true),
            new("2.1.3")
        ]);
        using var updates = fixture.CreateService();
        Assert.IsTrue(updates.CanCheckOnStartup);
        await updates.CheckAndDownloadAsync();
        Assert.AreEqual($"/SIP-Testing-Tool_{rid}_v{expected}.zip", fixture.DownloadUri!.AbsolutePath);
        Assert.IsTrue(updates.IsReady && fixture.Download!.IsChecksumVerified);
    }

    [TestMethod]
    [DataRow("win-arm64", "win-x64", ".zip")]
    [DataRow("win-x64", "win-arm64", ".zip")]
    [DataRow("linux-arm64", "linux-x64", ".AppImage")]
    [DataRow("linux-x64", "linux-arm64", ".AppImage")]
    public async Task PortableUpdateSelectsTheMatchingProcessArchitecture(string rid, string otherRid, string extension)
    {
        using var fixture = new UpdateFixture(runtimeFolder: rid, releases:
        [
            new("3.0.2", Rid: otherRid),
            new("3.0.1", OtherRid: otherRid)
        ]);
        using var updates = fixture.CreateService();
        await updates.CheckAndDownloadAsync();
        Assert.AreEqual($"/SIP-Testing-Tool_{rid}_v3.0.1{extension}", fixture.DownloadUri!.AbsolutePath);
        Assert.IsTrue(updates.IsReady && fixture.Download!.IsChecksumVerified);
    }

    [TestMethod]
    [DataRow("win-x64", ".zip")]
    [DataRow("win-arm64", ".zip")]
    [DataRow("linux-x64", ".AppImage")]
    [DataRow("linux-arm64", ".AppImage")]
    [DataRow("osx-x64", ".zip")]
    [DataRow("osx-arm64", ".zip")]
    public async Task CombinedReleasesSelectOnlyTheMatchingDesktopAsset(string rid, string extension)
    {
        foreach (var (current, expected) in new[] { ("3.0.0", "3.0.4"), ("3.0.0-beta.1", "3.1.0-beta.10") })
        {
            using var fixture = new UpdateFixture(currentVersion: current, runtimeFolder: rid, releases:
            [
                new("3.2.0", AssetNames: CombinedAssets("3.2.0").Where(name => !name.StartsWith("SIP-Testing-Tool_", StringComparison.Ordinal)).ToArray()),
                new("3.1.0-beta.10", Prerelease: true, AssetNames: CombinedAssets("3.1.0-beta.10")),
                new("3.0.4", AssetNames: CombinedAssets("3.0.4"))
            ]);
            using var updates = fixture.CreateService();
            await updates.CheckAndDownloadAsync();
            Assert.AreEqual($"/SIP-Testing-Tool_{rid}_v{expected}{extension}", fixture.DownloadUri!.AbsolutePath);
            Assert.IsTrue(updates.IsReady && fixture.Download!.IsChecksumVerified);
        }
    }

    private static string[] CombinedAssets(string version) =>
        (from rid in new[] { "win-x64", "win-arm64", "linux-x64", "linux-arm64", "osx-x64", "osx-arm64" }
         from product in new[] { "SIP-Console", "SIP-Mock-Server", "SIP-Testing-Tool" }
         let extension = product == "SIP-Testing-Tool" ? (rid.StartsWith("linux-", StringComparison.Ordinal) ? "AppImage" : "zip")
             : (rid.StartsWith("win-", StringComparison.Ordinal) ? "zip" : "tar.gz")
         select $"{product}_{rid}_v{version}.{extension}").ToArray();

    [TestMethod]
    [DataRow("win-arm64", "win-x64")]
    [DataRow("linux-arm64", "linux-x64")]
    [DataRow("osx-arm64", "osx-x64")]
    [DataRow("osx-x64", "osx-arm64")]
    public async Task UpdaterDoesNotFallBackToTheOtherArchitecture(string rid, string otherRid)
    {
        using var fixture = new UpdateFixture(runtimeFolder: rid, releases: [new("99.0.0", Rid: otherRid)]);
        using var updates = fixture.CreateService();
        Assert.AreEqual("A newer release has no compatible update for this installation.", await updates.CheckAndDownloadAsync());
        Assert.IsFalse(updates.IsReady);
        Assert.AreEqual(0, fixture.DownloadCount);
    }

    [TestMethod]
    public async Task NewerReleaseForOtherDistributionsReportsNoCompatibleUpdate()
    {
        using var fixture = new UpdateFixture(releases: [new("99.0.0", Rid: "unsupported-rid")]);
        using var updates = fixture.CreateService();
        Assert.AreEqual("A newer release has no compatible update for this installation.", await updates.CheckAndDownloadAsync());
        Assert.IsFalse(updates.IsReady);
        Assert.AreEqual(0, fixture.DownloadCount);
    }

    [TestMethod]
    public async Task MacWithoutAnIdentifiedBundleCanStartAndProvidesReopenGuidance()
    {
        using var updates = new UpdateService(_ => throw new AssertFailedException("Update check should be unavailable."),
            supportsUpdates: false, currentVersion: "3.0.0", runtimeFolder: "osx-arm64");
        Assert.IsFalse(updates.CanCheckOnStartup);
        StringAssert.Contains(await updates.CheckAndDownloadAsync(), "Reopen the intended installed app in Finder");
    }

    [TestMethod]
    public async Task InvalidOrMissingChecksumsNeverEnableRestart()
    {
        foreach (var digest in new string?[] { new string('0', 64), null, "invalid", new string('a', 63), new string('g', 64) })
        {
            using var fixture = new UpdateFixture(digest);
            using var updates = fixture.CreateService();
            await Assert.ThrowsAsync<InvalidDataException>(() => updates.CheckAndDownloadAsync());
            Assert.IsFalse(updates.IsReady);
            await Assert.ThrowsAsync<InvalidOperationException>(() => updates.PrepareRestartAsync());
        }
    }

    [TestMethod]
    [DataRow("win-x64")]
    [DataRow("linux-x64")]
    public async Task HistoricalSidecarIsVerifiedWhenGitHubDigestIsUnavailable(string rid)
    {
        using var fixture = new UpdateFixture(digest: null, sidecar: "valid", runtimeFolder: rid);
        using var updates = fixture.CreateService();
        await updates.CheckAndDownloadAsync();
        Assert.IsTrue(updates.IsReady);
        Assert.IsTrue(fixture.Download!.IsChecksumVerified);
        Assert.AreEqual(1, fixture.SidecarDownloadCount);
        await File.AppendAllTextAsync(fixture.Download.FilePath, "tampered historical update");
        await Assert.ThrowsAsync<InvalidDataException>(() => updates.PrepareRestartAsync());
        Assert.IsFalse(updates.IsReady);
        Assert.IsFalse(fixture.Download.FileExists);
    }

    [TestMethod]
    [DataRow("osx-arm64")]
    [DataRow("osx-x64")]
    public async Task MacZipRequiresTheGitHubAssetDigest(string rid)
    {
        using var fixture = new UpdateFixture(digest: null, sidecar: "valid", runtimeFolder: rid);
        using var updates = fixture.CreateService();
        await Assert.ThrowsAsync<InvalidDataException>(() => updates.CheckAndDownloadAsync());
        Assert.IsFalse(updates.IsReady);
        Assert.AreEqual(0, fixture.SidecarDownloadCount);
        await Assert.ThrowsAsync<InvalidOperationException>(() => updates.PrepareRestartAsync());
    }

    [TestMethod]
    [DataRow("invalid")]
    [DataRow("mismatch")]
    public async Task InvalidHistoricalSidecarNeverEnablesInstallation(string sidecar)
    {
        using var fixture = new UpdateFixture(digest: null, sidecar: sidecar, runtimeFolder: "win-x64");
        using var updates = fixture.CreateService();
        await Assert.ThrowsAsync<InvalidDataException>(() => updates.CheckAndDownloadAsync());
        Assert.IsFalse(updates.IsReady);
        Assert.AreEqual(1, fixture.SidecarDownloadCount);
        await Assert.ThrowsAsync<InvalidOperationException>(() => updates.PrepareRestartAsync());
    }

    [TestMethod]
    public async Task NativeDigestTakesPrecedenceOverHistoricalSidecar()
    {
        using var fixture = new UpdateFixture(sidecar: "invalid");
        using var updates = fixture.CreateService();
        await updates.CheckAndDownloadAsync();
        Assert.IsTrue(updates.IsReady);
        Assert.AreEqual(0, fixture.SidecarDownloadCount);
    }

    [TestMethod]
    public async Task NativeDigestFailureCannotBeBypassedWithAValidHistoricalSidecar()
    {
        foreach (var digest in new[] { new string('0', 64), "malformed" })
        {
            using var fixture = new UpdateFixture(digest: digest, sidecar: "valid");
            using var updates = fixture.CreateService();
            await Assert.ThrowsAsync<InvalidDataException>(() => updates.CheckAndDownloadAsync());
            Assert.IsFalse(updates.IsReady);
            Assert.AreEqual(0, fixture.SidecarDownloadCount);
            await Assert.ThrowsAsync<InvalidOperationException>(() => updates.PrepareRestartAsync());
        }
    }

    [TestMethod]
    public async Task DraftsAndPrereleasesAreIgnored()
    {
        using var fixture = new UpdateFixture(releases: [new("99.0.0", Draft: true), new("99.0.0", Prerelease: true)]);
        using var updates = fixture.CreateService();
        Assert.AreEqual("You have the latest version.", await updates.CheckAndDownloadAsync());
        Assert.IsFalse(updates.IsReady);
        Assert.AreEqual(0, fixture.DownloadCount);
    }

    [TestMethod]
    [DataRow("2.1.2-beta.1", "2.1.2-beta.2")]
    [DataRow("2.1.2-beta.2", "2.1.2-beta.10")]
    [DataRow("2.1.2-beta.10", "2.1.2-rc.1")]
    [DataRow("2.1.2-beta.2+commit.123", "2.1.2")]
    [DataRow("2.1.2-beta.2", "2.1.3-beta.1")]
    [DataRow("2.1.2", "2.1.3")]
    [DataRow("3.0.0-beta.5", "3.0.0-beta.6")]
    [DataRow("3.0.0-beta.9", "3.0.0-beta.10")]
    [DataRow("3.0.0-beta.5+build.001.commit", "3.0.0-beta.6+build.002")]
    public async Task NewerSemanticVersionIsDownloaded(string current, string next)
    {
        using var fixture = new UpdateFixture(currentVersion: current,
            releases: [new(next, Prerelease: next.Contains('-'))]);
        using var updates = fixture.CreateService();
        await updates.CheckAndDownloadAsync();
        Assert.IsTrue(updates.IsReady);
        Assert.AreEqual("v" + next, fixture.Download!.Release.TagName);
    }

    [TestMethod]
    [DataRow("2.1.2-beta.10", "2.1.2-beta.2", true)]
    [DataRow("2.1.2-beta.2", "2.1.2-beta.2", true)]
    [DataRow("2.1.2-beta.2+commit.one", "2.1.2-beta.2+commit.two", true)]
    [DataRow("2.1.2-beta.2", "2.1.1", false)]
    [DataRow("2.1.2", "2.1.2-beta.10", true)]
    [DataRow("2.1.2", "2.1.3-beta.1", true)]
    [DataRow("2.1.2", "2.1.3-beta.1", false)]
    [DataRow("2.1.2", "2.1.3", true)]
    public async Task EqualOlderAndOutOfChannelReleasesAreNotDownloaded(string current, string candidate, bool prerelease)
    {
        using var fixture = new UpdateFixture(currentVersion: current, releases: [new(candidate, Prerelease: prerelease)]);
        using var updates = fixture.CreateService();
        Assert.AreEqual("You have the latest version.", await updates.CheckAndDownloadAsync());
        Assert.IsFalse(updates.IsReady);
        Assert.AreEqual(0, fixture.DownloadCount);
    }

    [TestMethod]
    public async Task HighestCompatibleSemanticVersionWinsRegardlessOfReleaseOrder()
    {
        using var fixture = new UpdateFixture(currentVersion: "2.1.2-beta.1", releases:
        [
            new("2.1.2-beta.2", Prerelease: true),
            new("2.1.2-rc.1", Prerelease: true),
            new("2.1.2-beta.11", Prerelease: true),
            new("2.1.2"),
            new("2.1.2-beta.10", Prerelease: true)
        ]);
        using var updates = fixture.CreateService();
        await updates.CheckAndDownloadAsync();
        Assert.AreEqual("v2.1.2", fixture.Download!.Release.TagName);
        Assert.AreEqual(1, fixture.DownloadCount);
    }

    [TestMethod]
    public async Task BetaBuildsIgnoreDraftsUnpublishedInvalidAndMismatchedDownloads()
    {
        using var fixture = new UpdateFixture(currentVersion: "2.1.2-beta.1", releases:
        [
            new("9.0.0-beta.1", Draft: true, Prerelease: true),
            new("8.0.0-beta.1", Prerelease: true, Published: false),
            new("7.0.0-beta.1", Prerelease: true, Rid: "unsupported-rid"),
            new("6.0.0-beta.1", Prerelease: true, AssetVersion: "6.0.0"),
            new("5.0.0-beta.01", Prerelease: true),
            new("4.0.0-beta.1", Prerelease: true, Tag: "release-4.0.0-beta.1"),
            new("2.1.2-beta.2", Prerelease: true)
        ]);
        using var updates = fixture.CreateService();
        await updates.CheckAndDownloadAsync();
        Assert.AreEqual("v2.1.2-beta.2", fixture.Download!.Release.TagName);
    }

    [TestMethod]
    public async Task StableBuildSelectsStableReleaseEvenWhenANewerBetaExists()
    {
        using var fixture = new UpdateFixture(currentVersion: "2.1.2", releases:
        [
            new("2.2.0-beta.1", Prerelease: true),
            new("2.1.3"),
            new("2.1.4-beta.1") // A missing GitHub prerelease flag must not expose a beta to stable users.
        ]);
        using var updates = fixture.CreateService();
        await updates.CheckAndDownloadAsync();
        Assert.AreEqual("v2.1.3", fixture.Download!.Release.TagName);
    }

    [TestMethod]
    public async Task TamperingAfterDownloadInvalidatesThePendingUpdate()
    {
        using var fixture = new UpdateFixture();
        using var updates = fixture.CreateService();
        await updates.CheckAndDownloadAsync();
        await File.AppendAllTextAsync(fixture.Download!.FilePath, "changed after verification");
        await Assert.ThrowsAsync<InvalidDataException>(() => updates.PrepareRestartAsync());
        Assert.IsFalse(updates.IsReady);
        Assert.IsFalse(fixture.Download.FileExists);
    }

    internal const string OtherRepository = "https://github.com/local/another-repository";

    [TestMethod]
    [DataRow("")]
    [DataRow(OtherRepository)]
    [DataRow("https://example.test/invalid")]
    public async Task ChangingTheRepositoryDiscardsThePreviousDownload(string nextRepository)
    {
        using var first = new UpdateFixture();
        using var next = new UpdateFixture();
        using var updates = new UpdateService(url =>
            (url == UpdateService.DefaultRepositoryUrl ? first : next).CreateUpdater(url), true, "2.1.1");
        await updates.CheckAndDownloadAsync();
        var staleState = updates.State;
        var original = first.Download!;
        var unrelated = Path.Combine(Path.GetDirectoryName(original.FilePath)!, "unrelated");
        await File.WriteAllTextAsync(unrelated, "keep me");
        try
        {
            await updates.SetRepositoryAsync(nextRepository);
            Assert.IsFalse(updates.IsReady);
            Assert.IsFalse(original.FileExists);
            Assert.AreEqual("keep me", await File.ReadAllTextAsync(unrelated));
            await Assert.ThrowsAsync<InvalidOperationException>(() => updates.PrepareRestartAsync());

            var status = await updates.CheckAndDownloadAsync();
            if (nextRepository == OtherRepository)
            {
                Assert.IsTrue(updates.IsReady);
                Assert.AreEqual(OtherRepository, next.RequestedRepository);
                await Assert.ThrowsAsync<InvalidOperationException>(() => updates.PrepareRestartAsync(staleState));
                Assert.IsTrue(updates.IsReady);
            }
            else
            {
                Assert.AreEqual(nextRepository.Length == 0 ? "No update repository configured."
                    : "Update check unavailable. Try again later.", status);
                Assert.IsFalse(updates.IsReady);
                Assert.IsNull(next.Manager);
            }
            Assert.AreEqual(1, first.DownloadCount);
        }
        finally
        {
            File.Delete(unrelated);
            Directory.Delete(Path.GetDirectoryName(unrelated)!);
        }
    }

    [TestMethod]
    [DataRow("")]
    [DataRow(OtherRepository)]
    public async Task ObsoleteDiscoveryCannotDownloadOrPublish(string nextRepository)
    {
        var gate = new PhaseGate();
        using var first = new UpdateFixture(beforePage: (_, _) => gate.PauseAsync());
        using var next = new UpdateFixture();
        using var updates = new UpdateService(url =>
            (url == UpdateService.DefaultRepositoryUrl ? first : next).CreateUpdater(url), true, "2.1.1");
        var old = updates.CheckAndDownloadAsync();
        try
        {
            await gate.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await updates.SetRepositoryAsync(nextRepository);
            await updates.CheckAndDownloadAsync();
            var current = updates.State;
            gate.Release.TrySetResult();
            await Assert.ThrowsAsync<OperationCanceledException>(() => old);
            Assert.AreSame(current, updates.State);
            Assert.AreEqual(nextRepository == OtherRepository, updates.IsReady);
            Assert.AreEqual(0, first.DownloadCount);
        }
        finally { gate.Release.TrySetResult(); }
    }

    [TestMethod]
    [DataRow(false, false)]
    [DataRow(true, false)]
    [DataRow(true, true)]
    public async Task LateDownloadCannotReplaceNewerState(bool returnToOriginalRepository, bool fail)
    {
        var gate = new PhaseGate();
        using var first = new UpdateFixture(onDownloaded: _ => gate.PauseAsync().GetAwaiter().GetResult(),
            beforeDownload: fail ? async () =>
            {
                await gate.PauseAsync();
                throw new IOException("Obsolete operation failed.");
            } : null);
        using var next = new UpdateFixture();
        var checks = 0;
        using var updates = new UpdateService(url => (++checks == 1 ? first : next).CreateUpdater(url), true, "2.1.1");
        var old = Task.Run(() => updates.CheckAndDownloadAsync());
        try
        {
            await gate.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await updates.SetRepositoryAsync(OtherRepository);
            if (returnToOriginalRepository) { await updates.SetRepositoryAsync(UpdateService.DefaultRepositoryUrl); }
            await updates.CheckAndDownloadAsync();

            var current = updates.State;
            var newAsset = next.Download!;
            gate.Release.TrySetResult();
            if (fail) { await Assert.ThrowsAsync<IOException>(() => old); }
            else
            {
                await Assert.ThrowsAsync<OperationCanceledException>(() => old);
                Assert.IsFalse(first.Download!.FileExists);
                Assert.AreNotEqual(first.Download.FilePath, newAsset.FilePath);
            }
            Assert.AreSame(current, updates.State);
            Assert.IsTrue(updates.IsReady && newAsset.FileExists);
            Assert.AreEqual(returnToOriginalRepository ? UpdateService.DefaultRepositoryUrl : OtherRepository, next.RequestedRepository);
        }
        finally { gate.Release.TrySetResult(); }
    }

    [TestMethod]
    public async Task ClearingDuringAPartialDownloadCleansTheWorkspace()
    {
        var gate = new PhaseGate();
        const string version = "98.123.1";
        using var fixture = new UpdateFixture(releases: [new(version)], partialDownload: gate);
        using var updates = fixture.CreateService();
        var check = updates.CheckAndDownloadAsync();
        try
        {
            await gate.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var workspaces = Directory.EnumerateDirectories(Path.GetTempPath(), "StageKit.Updatum-*")
                .Where(path => Directory.EnumerateFiles(path, "*v" + version + "*").Any()).ToArray();
            Assert.HasCount(1, workspaces);
            await updates.SetRepositoryAsync("");
            await Assert.ThrowsAsync<OperationCanceledException>(() => check);
            Assert.IsFalse(Directory.Exists(workspaces[0]));
            Assert.AreEqual("No update repository configured.", updates.State.Status);
            Assert.IsFalse(updates.IsReady);
        }
        finally { gate.Release.TrySetResult(); }
    }

    [TestMethod]
    public async Task LockedObsoleteArtifactRemainsIneligibleForInstallation()
    {
        if (!OperatingSystem.IsWindows()) { Assert.Inconclusive("Uses Windows file sharing to prevent deletion."); }
        using var fixture = new UpdateFixture();
        using var updates = fixture.CreateService();
        await updates.CheckAndDownloadAsync();
        var artifact = fixture.Download!;
        try
        {
            using var locked = File.Open(artifact.FilePath, System.IO.FileMode.Open, FileAccess.Read, FileShare.Read);
            await updates.SetRepositoryAsync("");
            Assert.IsTrue(artifact.FileExists);
            Assert.IsFalse(updates.IsReady);
            await Assert.ThrowsAsync<InvalidOperationException>(() => updates.PrepareRestartAsync());
        }
        finally { artifact.SafeDeleteFile(); }
    }

    [TestMethod]
    public async Task CheckingAgainReplacesMissingStagedArtifact()
    {
        using var fixture = new UpdateFixture();
        using var updates = fixture.CreateService();
        await updates.CheckAndDownloadAsync();
        var missing = fixture.Download!;
        File.Delete(missing.FilePath);

        Assert.AreEqual("Update downloaded. Restart when you are ready.", await updates.CheckAndDownloadAsync());
        Assert.AreEqual(2, fixture.DownloadCount);
        Assert.AreNotEqual(missing.FilePath, fixture.Download!.FilePath);
        Assert.IsTrue(updates.IsReady && fixture.Download.FileExists);
    }

    [TestMethod]
    public async Task MissingStagedArtifactDisablesRestart()
    {
        using var fixture = new UpdateFixture();
        using var updates = fixture.CreateService();
        await updates.CheckAndDownloadAsync();
        File.Delete(fixture.Download!.FilePath);
        await Assert.ThrowsAsync<FileNotFoundException>(() => updates.PrepareRestartAsync());
        Assert.IsFalse(updates.IsReady);
    }

    [TestMethod]
    public async Task RepositoryChangeWaitsForAdmittedInstallerHandoff()
    {
        var gate = new PhaseGate();
        using var fixture = new UpdateFixture();
        using var updates = fixture.CreateService(async (_, asset, _) =>
        {
            await gate.PauseAsync();
            Assert.AreSame(fixture.Download, asset);
            Assert.IsTrue(asset.FileExists);
            return true;
        });
        await updates.CheckAndDownloadAsync();
        var handoff = updates.PrepareRestartAsync();
        try
        {
            await gate.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var change = updates.SetRepositoryAsync(OtherRepository);
            Assert.IsFalse(change.IsCompleted);
            Assert.IsFalse(updates.IsReady);
            gate.Release.TrySetResult();
            await handoff;
            await change;
            Assert.IsTrue(fixture.Download!.FileExists, "The installer owns the handed-off artifact.");
            Assert.IsFalse(updates.IsReady);
            await Assert.ThrowsAsync<InvalidOperationException>(() => updates.PrepareRestartAsync());
        }
        finally
        {
            gate.Release.TrySetResult();
            await handoff;
            fixture.Download?.SafeDeleteFile();
        }
    }

    [TestMethod]
    public async Task CancellingOrDisposingDownloadDoesNotLeaveAnUpdateReady()
    {
        using var fixture = new UpdateFixture(blockDownload: true);
        using var updates = fixture.CreateService();
        var check = updates.CheckAndDownloadAsync();
        await fixture.DownloadStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.AreEqual("An update operation is already running.", await updates.CheckAndDownloadAsync());
        await Assert.ThrowsAsync<InvalidOperationException>(() => updates.PrepareRestartAsync());
        updates.Dispose();
        await Assert.ThrowsAsync<OperationCanceledException>(async () => await check);
        Assert.IsFalse(updates.IsReady);
    }

    // Exercise the released Updatum client, with GitHub and download transport replaced locally.
    internal sealed record ReleaseSpec(string Version, bool Draft = false, bool Prerelease = false,
        string? Rid = null, bool Published = true, string? AssetVersion = null, string? Tag = null, int PublishedDay = 1,
        string? OtherRid = null, string[]? AssetNames = null);

    internal sealed class PhaseGate
    {
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task PauseAsync()
        {
            Entered.TrySetResult();
            return Release.Task;
        }
    }

    internal sealed class UpdateFixture : IDisposable
    {
        private readonly byte[] payload = "local verified update fixture"u8.ToArray();
        private readonly string? digest;
        private readonly string? sidecar;
        private readonly string currentVersion;
        private readonly bool blockDownload;
        private readonly HttpClient http;
        private readonly Func<int, CancellationToken, Task>? beforePage;
        private readonly ReleaseSpec[][] pages;
        private readonly string runtimeFolder;
        private readonly Dictionary<ReleaseSpec, int> releaseIds;
        private readonly Action<int, HttpResponseMessage>? changePage;
        public List<Uri> PageRequests { get; } = [];
        private readonly Func<Task>? beforeDownload;
        private readonly Action<UpdatumDownloadedAsset>? onDownloaded;
        private readonly PhaseGate? partialDownload;
        public string? RequestedRepository { get; private set; }
        public int DownloadCount { get; private set; }
        public int SidecarDownloadCount { get; private set; }
        public Uri? DownloadUri { get; private set; }
        public UpdatumManager? Manager { get; private set; }
        public UpdatumDownloadedAsset? Download { get; private set; }
        public TaskCompletionSource DownloadStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public UpdateFixture(string? digest = "valid", bool blockDownload = false,
            string currentVersion = "2.1.1", ReleaseSpec[]? releases = null, string? sidecar = null,
            Func<int, CancellationToken, Task>? beforePage = null, Func<Task>? beforeDownload = null,
            Action<UpdatumDownloadedAsset>? onDownloaded = null, PhaseGate? partialDownload = null,
            ReleaseSpec[][]? pages = null, Action<int, HttpResponseMessage>? changePage = null, string? runtimeFolder = null)
        {
            this.runtimeFolder = runtimeFolder ?? UpdateService.RuntimeFolder;
            this.digest = digest == "valid" ? Convert.ToHexString(SHA256.HashData(payload)) : digest;
            this.sidecar = sidecar;
            this.pages = pages ?? [releases ?? [new("99.0.0")]];
            releaseIds = this.pages.SelectMany(page => page).Distinct().Select((release, index) => (release, id: index + 1))
                .ToDictionary(pair => pair.release, pair => pair.id);
            this.currentVersion = currentVersion;
            this.blockDownload = blockDownload;
            this.beforePage = beforePage;
            this.changePage = changePage;
            this.beforeDownload = beforeDownload;
            this.onDownloaded = onDownloaded;
            this.partialDownload = partialDownload;
            http = new HttpClient(new AssetHandler(this));
        }

        public UpdateService CreateService(Func<UpdatumManager, UpdatumDownloadedAsset, CancellationToken, Task<bool>>? install = null, TimeProvider? timeProvider = null)
            => new(CreateUpdater, true, currentVersion, install, timeProvider, runtimeFolder: runtimeFolder);

        public (UpdatumManager, HttpClient) CreateUpdater(string repository)
        {
            RequestedRepository = repository;
            var github = new GitHubClient(new Connection(new ProductHeaderValue("SipUpdateTests"), new MockGitHub(request =>
            {
                StringAssert.Contains(request.Endpoint.ToString(), "/assets/");
                return new Response(JsonSerializer.Serialize(new { digest = digest == null ? null : "sha256:" + digest }));
            })));
            var constructor = typeof(UpdatumManager).GetConstructor(BindingFlags.Instance | BindingFlags.NonPublic, null, [typeof(string), typeof(string), typeof(GitHubClient)], null)!;
            Manager = (UpdatumManager)constructor.Invoke(["local", "fixture", github]);
            typeof(UpdatumManager).GetProperty(nameof(UpdatumManager.AssetHttpClient))!.SetValue(Manager, http);
            Manager.DownloadCompleted += (_, download) =>
            {
                Download = download;
                onDownloaded?.Invoke(download);
            };
            return (Manager, http);
        }

        private object Release(ReleaseSpec release, int id)
        {
            var name = "SIP-Testing-Tool_" + (release.Rid ?? runtimeFolder) + "_v" + (release.AssetVersion ?? release.Version)
                + (runtimeFolder.StartsWith("linux-", StringComparison.Ordinal) ? ".AppImage" : ".zip");
            var tag = release.Tag ?? "v" + release.Version;
            var assets = release.AssetNames is { } names
                ? names.Select((asset, index) => Asset(asset, id * 10000 + index, payload.Length)).ToList()
                : new List<object> { Asset(name, id, payload.Length) };
            if (release.OtherRid is { } otherRid)
            {
                assets.Insert(0, Asset(name.Replace($"_{runtimeFolder}_", $"_{otherRid}_", StringComparison.Ordinal), id + 2000, payload.Length));
            }
            if (sidecar != null) { assets.Add(Asset(name + ".sha256", id + 1000, 80)); }
            return new
            {
                url = $"https://api.github.com/repos/local/fixture/releases/{id}",
                html_url = "https://github.com/local/fixture/releases/tag/" + tag,
                assets_url = $"https://api.github.com/repos/local/fixture/releases/{id}/assets",
                upload_url = $"https://uploads.github.com/repos/local/fixture/releases/{id}/assets",
                id, node_id = "fixture", tag_name = tag, target_commitish = "master", name = "Fixture", body = "",
                draft = release.Draft, prerelease = release.Prerelease, created_at = DateTimeOffset.UtcNow,
                published_at = release.Published ? (DateTimeOffset?)DateTimeOffset.UnixEpoch.AddDays(release.PublishedDay) : null,
                assets
            };
        }

        private object Asset(string name, int id, int size) => new
        {
            url = $"https://api.github.com/repos{new Uri(RequestedRepository!).AbsolutePath}/releases/assets/{id}", id, node_id = "asset",
            name, label = "", state = "uploaded", content_type = "application/octet-stream", size,
            download_count = 0, created_at = DateTimeOffset.UtcNow, updated_at = DateTimeOffset.UtcNow,
            browser_download_url = "https://update-fixture.invalid/" + name
        };

        public void Dispose() => http.Dispose();

        private sealed class AssetHandler(UpdateFixture fixture) : HttpMessageHandler
        {
            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                var uri = request.RequestUri!;
                if (uri.Host == "api.github.com")
                {
                    var repoPath = "/repos" + new Uri(fixture.RequestedRepository!).AbsolutePath;
                    if (uri.AbsolutePath == repoPath) { return new(HttpStatusCode.OK) { Content = new StringContent("""{"id":42}""") }; }
                    Assert.IsTrue(uri.AbsolutePath == repoPath + "/releases" || uri.AbsolutePath == "/repositories/42/releases");
                    var page = int.Parse(System.Web.HttpUtility.ParseQueryString(uri.Query)["page"] ?? "1");
                    fixture.PageRequests.Add(uri);
                    if (fixture.beforePage != null) { await fixture.beforePage(page, cancellationToken); }
                    var releases = fixture.pages[page - 1].Select(release => fixture.Release(release, fixture.releaseIds[release]));
                    var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(releases)) };
                    if (page < fixture.pages.Length)
                    {
                        response.Headers.Add("Link", $"<https://api.github.com/repositories/42/releases?page={page + 1}>; rel=\"next\"");
                    }
                    fixture.changePage?.Invoke(page, response);
                    return response;
                }
                Assert.AreEqual("update-fixture.invalid", uri.Host);
                if (uri.AbsolutePath.EndsWith(".sha256", StringComparison.Ordinal))
                {
                    fixture.SidecarDownloadCount++;
                    var checksum = fixture.sidecar switch
                    {
                        "valid" => Convert.ToHexString(SHA256.HashData(fixture.payload)),
                        "mismatch" => new string('0', 64),
                        _ => "invalid checksum"
                    };
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent(checksum + "  " + Path.GetFileName(uri.AbsolutePath)[..^7] + "\n")
                    };
                }
                fixture.DownloadCount++;
                fixture.DownloadUri = uri;
                fixture.DownloadStarted.TrySetResult();
                if (fixture.blockDownload) { await Task.Delay(Timeout.Infinite, cancellationToken); }
                if (fixture.beforeDownload != null) { await fixture.beforeDownload(); }
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = fixture.partialDownload is { } gate
                        ? new StreamContent(new PartialAssetStream(fixture.payload, gate))
                        : new ByteArrayContent(fixture.payload)
                };
            }
        }
        private sealed class PartialAssetStream(byte[] payload, PhaseGate gate) : MemoryStream(payload)
        {
            public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            {
                if (Position == 0) { return await base.ReadAsync(buffer[..4], cancellationToken); }
                await gate.PauseAsync().WaitAsync(cancellationToken);
                return await base.ReadAsync(buffer, cancellationToken);
            }
        }

        private sealed class MockGitHub(Func<Octokit.Internal.IRequest, IResponse> response) : Octokit.Internal.IHttpClient
        {
            public Task<IResponse> Send(Octokit.Internal.IRequest request, CancellationToken cancellationToken, Func<object, object> postProcessing) => Task.FromResult(response(request));
            public void SetRequestTimeout(TimeSpan timeout) { }
            public void Dispose() { }
        }
        private sealed class Response(string body) : IResponse
        {
            public object Body => body;
            public IReadOnlyDictionary<string, string> Headers { get; } = new Dictionary<string, string>();
            public ApiInfo ApiInfo { get; } = new(new Dictionary<string, Uri>(), [], [], "", new RateLimit(), TimeSpan.Zero);
            public HttpStatusCode StatusCode => HttpStatusCode.OK;
            public string ContentType => "application/json";
        }
    }
}
