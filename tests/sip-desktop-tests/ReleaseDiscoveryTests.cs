using System.Net;
using System.Text.Json.Nodes;
using Clc.Sip.Desktop.Services;
using Microsoft.Extensions.Time.Testing;
using static Clc.Sip.Desktop.Tests.UpdateServiceTests;

namespace Clc.Sip.Desktop.Tests;

[TestClass]
public class ReleaseDiscoveryTests
{
    private const string Unavailable = "Update check unavailable. Try again later.";
    private const string NumericPage = "https://api.github.com/repositories/42/releases?page=";

    [TestMethod]
    public async Task StableUpgradeBehindThirtyPrereleasesIsVerifiedAndAdmittedForInstall()
    {
        var betas = Enumerable.Range(1, 30).Select(n => new ReleaseSpec($"9.0.0-beta.{n}", Prerelease: true)).ToArray();
        using var fixture = new UpdateFixture(pages: [betas, [new("3.0.0")]]);
        var installed = false;
        using var updates = fixture.CreateService((_, asset, _) =>
        {
            Assert.AreSame(fixture.Download, asset);
            Assert.AreEqual("v3.0.0", asset.Release.TagName);
            installed = asset.IsChecksumVerified && asset.FileExists;
            return Task.FromResult(true);
        });
        try
        {
            await updates.CheckAndDownloadAsync();
            Assert.IsTrue(updates.IsReady);
            Assert.AreEqual(1, fixture.DownloadCount);
            Assert.AreEqual(NumericPage + "2", fixture.PageRequests[1].AbsoluteUri);
            await updates.PrepareRestartAsync();
            Assert.IsTrue(installed);
        }
        finally { fixture.Download?.SafeDeleteFile(); }
    }

    [TestMethod]
    public async Task HighestCompatibleVersionWinsAcrossDuplicatesAndIneligiblePages()
    {
        var older = new ReleaseSpec("2.2.0", PublishedDay: 10);
        using var fixture = new UpdateFixture(pages:
        [
            [older], [older, new("invalid"), new("8.0.0", Draft: true)],
            [new("3.0.0"), new("7.0.0", Rid: "unsupported")]
        ], changePage: (page, response) =>
        {
            response.Headers.Remove("Link");
            var header = page == 3 ? $"<{NumericPage}2>; rel=\"prev\""
                : $"<?page={page + 1}>; rel=\"next\", <{NumericPage}3>; rel=\"last\"";
            response.Headers.Add("Link", header);
        });
        using var updates = fixture.CreateService();
        await updates.CheckAndDownloadAsync();
        Assert.AreEqual("v3.0.0", fixture.Download!.Release.TagName);
        Assert.HasCount(3, fixture.PageRequests);
        Assert.AreEqual(1, fixture.DownloadCount);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task CurrentRequiresAllPagesEvenWhenEmpty(bool multiplePages)
    {
        using var fixture = new UpdateFixture(pages: multiplePages
            ? [[new("3.0.0-beta.1")], [], [new("2.1.1"), new("1.0.0")]] : [[]]);
        using var updates = fixture.CreateService();
        Assert.AreEqual("You have the latest version.", await updates.CheckAndDownloadAsync());
        Assert.HasCount(multiplePages ? 3 : 1, fixture.PageRequests);
        Assert.AreEqual(0, fixture.DownloadCount);
    }

    [TestMethod]
    [DataRow("<https://example.test/releases?page=2>; rel=\"next\"")]
    [DataRow("<https://api.github.com/repos/local/another/releases?page=2>; rel=\"next\"")]
    [DataRow("<https://api.github.com/repositories/123/releases?page=2>; rel=\"next\"")]
    [DataRow("<?page=2&filter=other>; rel=\"next\"")]
    [DataRow("<http://api.github.com/repositories/42/releases?page=2>; rel=\"next\"")]
    [DataRow("<https://x@api.github.com/repositories/42/releases?page=2>; rel=\"next\"")]
    [DataRow("broken; rel=\"next\"")]
    [DataRow("<?page=2>; rel=\"next")]
    [DataRow("<?page=2>; rel=\"next\", <?page=3>; rel=\"next\"")]
    [DataRow("<?page=1>; rel=\"last\", <?page=2>; rel=\"next\"")]
    [DataRow("<?page=2>; rel=\"last\"")]
    [DataRow("<?page=1>; rel=\"next\"")]
    [DataRow("<?page=3>; rel=\"next\"")]
    [DataRow("<?page=2&per_page=100>; rel=\"next\"")]
    public async Task InvalidContinuationFailsBeforeAnotherReleaseRequest(string link)
    {
        using var fixture = new UpdateFixture(changePage: (_, response) => response.Headers.TryAddWithoutValidation("Link", link));
        using var updates = fixture.CreateService();
        await Assert.ThrowsAsync<InvalidDataException>(() => updates.CheckAndDownloadAsync());
        Assert.HasCount(1, fixture.PageRequests);
        Assert.AreEqual(Unavailable, updates.State.Status);
        Assert.AreEqual(0, fixture.DownloadCount);
        Assert.IsFalse(updates.IsReady);
    }

    [TestMethod]
    [DataRow(1, 2)]
    [DataRow(2, 2)]
    [DataRow(2, 3)]
    [DataRow(3, 1)]
    public async Task ContradictoryPreviousLinkCannotCompleteDiscovery(int badPage, int previous)
    {
        using var fixture = new UpdateFixture(pages: [[new("2.1.1")], [new("3.0.0")], [new("4.0.0")]],
            changePage: (page, response) =>
            {
                if (page != badPage) { return; }
                response.Headers.Remove("Link");
                response.Headers.Add("Link", $"<?page={previous}>; rel=\"prev\"");
            });
        using var updates = fixture.CreateService();
        await Assert.ThrowsAsync<InvalidDataException>(() => updates.CheckAndDownloadAsync());
        Assert.HasCount(badPage, fixture.PageRequests);
        Assert.AreEqual(Unavailable, updates.State.Status);
        Assert.AreEqual(0, fixture.DownloadCount);
        Assert.IsFalse(updates.IsReady);
    }

    [TestMethod]
    public async Task MissingContinuationBeforeAdvertisedLastPageFailsTheCheck()
    {
        using var fixture = new UpdateFixture(pages: [[new("3.0.0")], []], changePage: (page, response) =>
        {
            if (page == 1) { response.Headers.Add("Link", $"<{NumericPage}3>; rel=\"last\""); }
        });
        using var updates = fixture.CreateService();
        await Assert.ThrowsAsync<InvalidDataException>(() => updates.CheckAndDownloadAsync());
        Assert.HasCount(2, fixture.PageRequests);
        Assert.AreEqual(Unavailable, updates.State.Status);
        Assert.AreEqual(0, fixture.DownloadCount);
    }

    [TestMethod]
    public async Task NetworkFailureOnRequiredPageLeavesCheckUnavailable()
    {
        using var fixture = new UpdateFixture(pages: [[new("3.0.0")], []],
            beforePage: (page, _) => page == 2 ? throw new HttpRequestException("Connection lost.") : Task.CompletedTask);
        using var updates = fixture.CreateService();
        await Assert.ThrowsAsync<HttpRequestException>(() => updates.CheckAndDownloadAsync());
        Assert.AreEqual(Unavailable, updates.State.Status);
        Assert.AreEqual(0, fixture.DownloadCount);
        Assert.IsFalse(updates.IsReady);
    }

    [TestMethod]
    [DataRow(1, 500)]
    [DataRow(2, 403)]
    [DataRow(2, 429)]
    [DataRow(2, 302)]
    public async Task FailedPagePreventsDownloadAndCurrentStatus(int failurePage, int status)
    {
        using var fixture = new UpdateFixture(pages: [[new("3.0.0")], []], changePage: (page, response) =>
        {
            if (page == failurePage) { response.StatusCode = (HttpStatusCode)status; }
        });
        using var updates = fixture.CreateService();
        await Assert.ThrowsAsync<HttpRequestException>(() => updates.CheckAndDownloadAsync());
        Assert.AreEqual(Unavailable, updates.State.Status);
        Assert.AreEqual(0, fixture.DownloadCount);
        Assert.IsFalse(updates.IsReady);
    }

    [TestMethod]
    [DataRow("not JSON")]
    [DataRow("{}")]
    [DataRow("[{}]")]
    [DataRow("[null]")]
    public async Task MalformedRequiredPageInvalidatesEarlierCandidate(string body)
    {
        using var fixture = new UpdateFixture(pages: [[new("3.0.0")], []], changePage: (page, response) =>
        {
            if (page == 2) { response.Content = new StringContent(body); }
        });
        using var updates = fixture.CreateService();
        await Assert.ThrowsAsync<Exception>(() => updates.CheckAndDownloadAsync());
        Assert.AreEqual(Unavailable, updates.State.Status);
        Assert.AreEqual(0, fixture.DownloadCount);
        Assert.IsFalse(updates.IsReady);
    }

    [TestMethod]
    [DataRow("url", null)]
    [DataRow("url", "\"https://example.test/releases/assets/2\"")]
    [DataRow("url", "\"https://api.github.com/repos/local/another/releases/assets/2\"")]
    [DataRow("url", "\"https://api.github.com/repos/clcdpc/sip-testing-tool/releases/assets/123\"")]
    [DataRow("size", null)]
    [DataRow("size", "-1")]
    [DataRow("size", "\"123\"")]
    public async Task InvalidAssetMetadataOnPageTwoPreventsAnyDownload(string field, string? replacementJson)
    {
        using var fixture = new UpdateFixture(pages: [[new("3.0.0")], [new("4.0.0")]], changePage: (page, response) =>
        {
            if (page != 2) { return; }
            using var stream = response.Content.ReadAsStream();
            var records = JsonNode.Parse(stream)!;
            var asset = records[0]!["assets"]![0]!.AsObject();
            if (replacementJson == null) { Assert.IsTrue(asset.Remove(field)); }
            else { asset[field] = JsonNode.Parse(replacementJson); }
            response.Content = new StringContent(records.ToJsonString());
        });
        using var updates = fixture.CreateService();
        await Assert.ThrowsAsync<InvalidDataException>(() => updates.CheckAndDownloadAsync());
        Assert.HasCount(2, fixture.PageRequests);
        Assert.AreEqual(Unavailable, updates.State.Status);
        Assert.AreEqual(0, fixture.DownloadCount);
        Assert.IsFalse(updates.IsReady);
    }

    [TestMethod]
    public async Task SecondPageGetsOnlyTheTimeLeftFromTheOriginalDeadline()
    {
        var clock = new FakeTimeProvider();
        var secondPage = new PhaseGate();
        CancellationToken secondRequest = default;
        using var fixture = new UpdateFixture(pages: [[new("3.0.0")], []], beforePage: (page, token) =>
        {
            if (page == 2)
            {
                secondRequest = token;
                return secondPage.PauseAsync().WaitAsync(token);
            }
            clock.Advance(TimeSpan.FromMinutes(4));
            return Task.CompletedTask;
        });
        using var updates = fixture.CreateService(timeProvider: clock);
        var check = updates.CheckAndDownloadAsync();
        try
        {
            await secondPage.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            clock.Advance(TimeSpan.FromSeconds(59));
            Assert.IsFalse(secondRequest.IsCancellationRequested);
            clock.Advance(TimeSpan.FromSeconds(1));
            Assert.IsTrue(secondRequest.IsCancellationRequested);
            await Assert.ThrowsAsync<OperationCanceledException>(() => check.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.HasCount(2, fixture.PageRequests);
            Assert.AreEqual(Unavailable, updates.State.Status);
            Assert.AreEqual(0, fixture.DownloadCount);
            Assert.IsFalse(updates.IsReady);
        }
        finally { secondPage.Release.TrySetResult(); }
    }

    [TestMethod]
    [DataRow("caller")]
    [DataRow("shutdown")]
    public async Task CancellationReachesThePendingSecondRequest(string cause)
    {
        var gate = new PhaseGate();
        using var caller = new CancellationTokenSource();
        using var fixture = new UpdateFixture(pages: [[new("3.0.0")], []],
            beforePage: (page, token) => page == 2 ? gate.PauseAsync().WaitAsync(token) : Task.CompletedTask);
        using var updates = fixture.CreateService();
        var check = updates.CheckAndDownloadAsync(caller.Token);
        try
        {
            await gate.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            if (cause == "caller") { caller.Cancel(); }
            if (cause == "shutdown") { updates.Dispose(); }
            await Assert.ThrowsAsync<OperationCanceledException>(() => check.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.AreEqual(cause == "shutdown" ? "" : Unavailable, updates.State.Status);
            Assert.AreEqual(0, fixture.DownloadCount);
            Assert.IsFalse(updates.IsReady);
        }
        finally { gate.Release.TrySetResult(); }
    }

    [TestMethod]
    [DataRow("", false, false)]
    [DataRow(OtherRepository, false, false)]
    [DataRow(OtherRepository, true, false)]
    [DataRow(OtherRepository, true, true)]
    public async Task LatePageCannotPublishAfterRepositoryChange(string repository, bool returnToOriginal, bool fail)
    {
        var gate = new PhaseGate();
        using var old = new UpdateFixture(pages: [[new("3.0.0")], [new("4.0.0")]], beforePage: async (page, _) =>
        {
            if (page != 2) { return; }
            await gate.PauseAsync();
            if (fail) { throw new IOException("Late transport failure."); }
        });
        using var next = new UpdateFixture();
        var checks = 0;
        using var updates = new UpdateService(url => (++checks == 1 ? old : next).CreateUpdater(url), true, "2.1.1");
        var obsolete = updates.CheckAndDownloadAsync();
        try
        {
            await gate.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await updates.SetRepositoryAsync(repository);
            if (returnToOriginal) { await updates.SetRepositoryAsync(UpdateService.DefaultRepositoryUrl); }
            await updates.CheckAndDownloadAsync();
            var current = updates.State;
            gate.Release.TrySetResult();
            if (fail) { await Assert.ThrowsAsync<IOException>(() => obsolete); }
            else { await Assert.ThrowsAsync<OperationCanceledException>(() => obsolete); }
            Assert.AreSame(current, updates.State);
            Assert.AreEqual(repository != "", updates.IsReady);
            Assert.AreEqual(0, old.DownloadCount);
        }
        finally { gate.Release.TrySetResult(); }
    }
}
