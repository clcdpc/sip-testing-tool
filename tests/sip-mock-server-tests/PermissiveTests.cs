using System.Globalization;
using Clc.Sip.Helpers;
using static Clc.Sip.MockServer.Tests.Fixture;

namespace Clc.Sip.MockServer.Tests;

[TestClass]
public sealed class PermissiveTests
{
    private const string Reader = "demo-reader";
    private const string Book = "demo-book";

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task ArbitraryCredentialsStillRequireLoginAndRespectSeededRestrictions(bool polaris)
    {
        using var log = new StringWriter();
        await using var server = Start(log: log);
        using var client = Connect(server, polaris ? SipProfile.Polaris : SipProfile.Standard);
        var beforeLogin = Reply(client.PatronInformation(PatronBarcode, "arbitrary-pin", "fine"), "64YYYY");
        Assert.AreEqual("N", Field(beforeLogin, "CQ"));
        Assert.AreEqual("", Field(beforeLogin, "AE"));
        Assert.IsEmpty(Fields(beforeLogin, "AV"));
        Assert.AreEqual("Log in to the mock server first.", Field(Reply(client.ItemInformation(ItemBarcode), "1801"), "AF"));

        Reply(client.Custom("9300CNfictional-login|"), "940");
        Reply(client.Custom("9300COfictional-password|"), "940");
        Reply(client.Login("fictional-login", "fictional-password", "UNKNOWN"), "940");
        Reply(client.Login("fictional-login", "fictional-password", pwdAlgorithm: "1"), "940");
        Reply(client.Login("fictional-login", "fictional-password", "WILLOW"), "941");
        Assert.AreEqual("WILLOW", Field(Reply(client.AcsStatus(), "98"), "AN"));

        var seeded = Reply(client.PatronInformation(PatronBarcode, "arbitrary-pin", "fine", terminalPassword: "fictional-terminal"), "64");
        Assert.AreEqual("Y", Field(seeded, "CQ"));
        Assert.AreEqual("Nora Vélin", Field(seeded, "AE"));
        Assert.AreEqual("20.89", Field(seeded, "BV"));
        Assert.HasCount(2, Fields(seeded, "AV"));
        foreach (var (barcode, reason, lost) in new[]
        {
            ("10000000000003", "expired", ' '), ("10000000000004", "blocked", ' '), ("10000000000007", "reported lost", 'Y')
        })
        {
            var status = Reply(client.PatronStatus(barcode, "arbitrary-pin"), "24YYYY");
            Assert.AreEqual("Y", Field(status, "CQ"));
            Assert.AreEqual(lost, status[6]);
            StringAssert.Contains(Field(Reply(client.ItemCheckOut(barcode, "arbitrary-pin", Book), "120"), "AF"), reason);
        }
        Assert.AreEqual("Far Shore Almanac", Field(Reply(client.ItemInformation("20000000000005"), "1813"), "AJ"));
        StringAssert.Contains(Field(Reply(client.ItemCheckOut(PatronBarcode, "", "20000000000005"), "120"), "AF"), "marked missing");

        foreach (var credential in new[] { "fictional-login", "fictional-password", "arbitrary-pin", "fictional-terminal" })
        {
            Assert.DoesNotContain(credential, log.ToString());
        }
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task GeneratedRecordsSupportTheOrdinaryCirculationWorkflow(bool polaris)
    {
        await using var server = Start();
        using var client = Connect(server, polaris ? SipProfile.Polaris : SipProfile.Standard);
        Reply(client.Login("local-user", "local-password", polaris ? "AUTHENTICATE_INSENSITIVE" : "MAIN", "ENVISIONWARE"), "941");

        var available = Reply(client.ItemInformation(Book, "arbitrary-terminal"), "18030201");
        Assert.AreEqual(Book, Field(available, "AB"));
        Assert.AreNotEqual("", Field(available, "AJ"));
        StringAssert.StartsWith(Field(available, "CH"), "Author ");
        Assert.AreEqual("MAIN", Field(available, "AQ"));
        Assert.AreEqual("MAIN", Field(available, "AP"));
        Assert.AreEqual("001", Field(available, "CK"));
        Assert.AreEqual("0", Field(available, "CF"));
        Assert.IsEmpty(Fields(available, "AH"));

        var status = Reply(client.PatronStatus(Reader, "arbitrary-pin"), "24              ");
        Assert.AreEqual("Y", Field(status, "BL"));
        Assert.AreEqual("Y", Field(status, "CQ"));
        var details = Reply(client.PatronInformation(Reader, "", "charged"), "64              ");
        Assert.AreEqual(Reader, Field(details, "AA"));
        Assert.AreEqual(Field(status, "AE"), Field(details, "AE"));
        Assert.AreNotEqual("", Field(details, "AE"));
        StringAssert.Contains(Field(details, "BD"), "Fernwater");
        StringAssert.EndsWith(Field(details, "BE"), "@fernwater.example");
        StringAssert.StartsWith(Field(details, "BF"), "202-555-01");
        Assert.AreEqual("0.00", Field(details, "BV"));
        Assert.IsEmpty(Fields(details, "AU"));
        if (polaris)
        {
            Assert.AreEqual(Reader, Field(details, "PB"));
            Assert.AreEqual(Field(status, "PC"), Field(details, "PC"));
            Assert.AreEqual(Field(details, "PC"), Field(details, "SI"));
            Assert.AreEqual("0.00", Field(details, "DB"));
            Assert.AreEqual("0.00", Field(details, "FA"));
            Assert.AreEqual("1992-03-12", Fields(details, "BC").Single().Meaning);
            Assert.AreEqual("20291020    235959", Field(details, "PX"));
            Assert.AreEqual("N", Field(details, "PY"));
            Assert.AreEqual("MAIN", Field(details, "PE"));
            Assert.AreEqual("Email reminders", Field(details, "U5"));
        }
        else
        {
            Assert.IsEmpty(Fields(details, "PC"));
        }

        var checkout = Reply(client.ItemCheckOut(Reader, "", Book), "121NNY");
        Assert.AreEqual(Field(available, "AJ"), Field(checkout, "AJ"));
        Assert.AreEqual(Field(checkout, "AH"), Field(Reply(client.ItemInformation(Book), "1804"), "AH"));
        Assert.AreEqual(Book, Field(Reply(client.PatronInformation(Reader, "", "charged"), "64"), "AU"));

        var renewal = Reply(client.Renew(Reader, "", null, Book), "301YNY");
        Assert.AreEqual("20261201    121500", Field(renewal, "AH"));
        const string secondBook = "demo-second-book";
        Reply(client.ItemCheckOut(Reader, "", secondBook), "121NNY");
        var bulk = Reply(client.RenewAll(Reader, ""), "66100010001");
        Assert.AreEqual(secondBook, Field(bulk, "BM"));
        StringAssert.StartsWith(Field(bulk, "BN"), Book + " ");

        var returned = Reply(client.ItemCheckIn(Book, Now, "MAIN"), "101YNN");
        Assert.AreEqual(Reader, Field(returned, "AA"));
        if (polaris)
        {
            Assert.AreEqual("FIC", Field(returned, "CR"));
            Assert.AreNotEqual("", Field(returned, "CS"));
        }
        Assert.AreEqual(Field(available, "AJ"), Field(Reply(client.ItemInformation(Book), "1803"), "AJ"));
        Assert.AreEqual(secondBook, Field(Reply(client.PatronInformation(Reader, "", "charged"), "64"), "AU"));
    }

    [TestMethod]
    public async Task ConcurrentCheckoutsShareGeneratedRecordsAcrossClientsUntilRestart()
    {
        var clock = new TestClock();
        string patronId;
        await using (var server = Start(clock: clock))
        {
            using (var first = Connect(server, SipProfile.Polaris))
            using (var second = Connect(server, SipProfile.Polaris))
            {
                Reply(first.Login("first-client", "local-password"), "941");
                Reply(second.Login("second-client", "local-password"), "941");
                var checkouts = await Task.WhenAll(new[] { first, second }.Select(client =>
                    Task.Run(() => client.ItemCheckOut(Reader, "", Book, renewalOk: "N"))));
                Reply(checkouts.Single(tx => tx.Response.StartsWith("121", StringComparison.Ordinal)), "121NNY");
                Reply(checkouts.Single(tx => tx.Response.StartsWith("120", StringComparison.Ordinal)), "120Y");

                var account = Reply(first.PatronInformation(Reader, "", "charged"), "64");
                patronId = Field(account, "PC");
                Assert.AreEqual(Book, Field(account, "AU"));
                Assert.AreEqual(patronId, Field(Reply(second.PatronStatus(Reader, "different-pin"), "24"), "PC"));
                var anotherId = Field(Reply(second.PatronStatus("other-reader", ""), "24"), "PC");
                Assert.AreEqual(int.Parse(patronId, CultureInfo.InvariantCulture) + 1, int.Parse(anotherId, CultureInfo.InvariantCulture));
                Reply(second.ItemCheckOut(Reader, "", ItemBarcode), "121NNY");
            }

            using var observer = Connect(server, SipProfile.Polaris);
            Reply(observer.Login("observer", "local-password"), "941");
            Assert.AreEqual(patronId, Field(Reply(observer.PatronStatus(Reader, ""), "24"), "PC"));
            Reply(observer.ItemInformation(Book), "1804");
            Reply(observer.ItemInformation(ItemBarcode), "1804");

            using var standard = Connect(server);
            Reply(standard.Login("observer", "local-password"), "941");
            Reply(standard.ItemInformation(Book), "1803");
            Assert.IsEmpty(Fields(Reply(standard.PatronInformation(Reader, "", "charged"), "64"), "AU"));
        }

        clock.Current = Now.AddDays(1);
        await using var restarted = Start(clock: clock);
        using var fresh = Connect(restarted, SipProfile.Polaris);
        Reply(fresh.Login("observer", "local-password"), "941");
        Reply(fresh.ItemInformation(ItemBarcode), "1803");
        Reply(fresh.ItemInformation(Book), "1803");
        Assert.AreEqual(patronId, Field(Reply(fresh.PatronStatus("first-after-restart", ""), "24"), "PC"));
        var regenerated = Reply(fresh.PatronInformation(Reader, "", "charged"), "64");
        Assert.AreNotEqual(patronId, Field(regenerated, "PC"));
        Assert.AreEqual("20291021    235959", Field(regenerated, "PX"));
        Assert.IsEmpty(Fields(regenerated, "AU"));
    }

    [TestMethod]
    public async Task GeneratedRecordsUseExistingNoticeFeeAndOfflineChronologyRules()
    {
        var clock = new TestClock();
        await using var server = Start(clock: clock);
        using var client = Connect(server, SipProfile.Polaris);
        Reply(client.Login("local-user", "local-password"), "941");
        Reply(client.NotificationUpdate(NoticeStatus.SuccessfulDelivery, Now, NoticeMedium.Email, NotificationType.Hold, Reader, Book), "44Y");
        Reply(client.NotificationUpdate(NoticeStatus.UnsuccessfulDelivery, Now.AddSeconds(-1), NoticeMedium.Email, NotificationType.Hold, Reader, Book), "44N");

        var offline = $"11YY{Date}{Now.AddMinutes(1).ToSipString()}AODEMO|AA{Reader}|AB{Book}|";
        Reply(client.Custom(offline), "121NNY");
        clock.Current = Now.AddMinutes(2);
        Reply(client.ItemCheckIn(Book, clock.Current), "101YNN");
        StringAssert.Contains(Field(Reply(client.Custom(offline), "120"), "AF"), "older than the item's latest");
        Assert.AreEqual("0.50", Field(Reply(client.PatronInformation(Reader, "", "fine"), "64"), "BV"));
        Reply(client.FeePaid(4, 0, 0.50m, Reader, ""), "38Y");
        Assert.AreEqual("0.00", Field(Reply(client.PatronInformation(Reader, "", "fine"), "64"), "BV"));
    }

    [TestMethod]
    public async Task InvalidAndIncidentalIdentifiersDoNotUseCapacityAndExistingRecordsRemainUsable()
    {
        await using var server = Start();
        using var client = Connect(server, SipProfile.Polaris);
        Reply(client.PatronStatus("before-login", ""), "24YYYY");
        Reply(client.ItemInformation("before-login"), "1801");
        Reply(client.Login("local-user", "local-password"), "941");
        using (var malformed = Connect(server, SipProfile.Polaris))
        {
            Reply(malformed.Login("local-user", "local-password"), "941");
            Reply(malformed.Custom($"17{Date}AODEMO|ABduplicate-field|ABanother-field|"), "96");
        }
        Reply(client.Custom($"23000{Date}AODEMO|"), "24YYYY");
        Reply(client.Custom($"17{Date}AODEMO|AB|"), "1801");
        Reply(client.Custom($"23000{Date}AOWRONG|AAwrong-institution|"), "24YYYY");
        Reply(client.ItemCheckOut("", "", "empty-reader-book"), "120");
        Reply(client.ItemCheckOut("empty-book-reader", "", ""), "120");
        Reply(client.ItemCheckOut("cancelled-reader", "", "cancelled-book", cancel: "Y"), "120");
        Reply(client.ItemCheckIn("wrong-branch-book", Now, "UNKNOWN"), "100");
        Assert.AreEqual("Invalid patron information range.", Field(Reply(client.PatronInformation("invalid-range-reader", "", BP: "2", BQ: "1"), "64"), "AF"));
        var titleOnly = Reply(client.Renew("title-only-reader", "", null, "", title: "An Unknown Title"), "300");
        Assert.AreEqual("Unknown item.", Field(titleOnly, "AF"));
        Assert.AreEqual("", Field(titleOnly, "AB"));
        Reply(client.Custom($"17{Date}AODEMO|AB{ItemBarcode}|AAincidental-reader|"), "1803");
        Reply(client.Custom($"23000{Date}AODEMO|AA{PatronBarcode}|ABincidental-book|"), "24");

        for (var i = 0; i < DemoData.GeneratedRecordLimit; i++)
        {
            Reply(client.ItemInformation($"catalog-{i}"), "1803");
        }
        var refusedCheckout = Reply(client.ItemCheckOut("refused-with-full-catalog", "", "overflow-book"), "120");
        Assert.AreEqual("Mock item generation limit reached.", Field(refusedCheckout, "AF"));
        var ids = new HashSet<string>(Enumerable.Range(42001, 7).Select(id => id.ToString(CultureInfo.InvariantCulture)));
        for (var i = 0; i < DemoData.GeneratedRecordLimit; i++)
        {
            var status = Reply(client.PatronStatus($"reader-{i}", ""), "24              ");
            Assert.IsTrue(ids.Add(Field(status, "PC")), "Every stored patron needs a distinct internal ID.");
        }

        Assert.AreEqual("Mock patron generation limit reached.", Field(Reply(client.PatronStatus("overflow-reader", ""), "24YYYY"), "AF"));
        Assert.AreEqual("Mock item generation limit reached.", Field(Reply(client.ItemInformation("overflow-book"), "1801"), "AF"));
        var notice = Reply(client.NotificationUpdate(NoticeStatus.SuccessfulDelivery, Now, NoticeMedium.Email, NotificationType.Hold,
            PatronBarcode, "overflow-book"), "44N");
        Assert.AreEqual("Mock item generation limit reached.", Field(notice, "AF"));
        Assert.AreEqual("Nora Vélin", Field(Reply(client.PatronStatus("nvelin", ""), "24"), "AE"));
        Reply(client.ItemInformation(ItemBarcode), "1803");
        Reply(client.ItemCheckOut("reader-0", "", "catalog-0"), "121NNY");
        Reply(client.ItemInformation("catalog-0"), "1804");
    }
}
