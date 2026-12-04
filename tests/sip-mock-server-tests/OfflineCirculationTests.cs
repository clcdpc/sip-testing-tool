using Clc.Sip.Helpers;
using static Clc.Sip.MockServer.Tests.Fixture;

namespace Clc.Sip.MockServer.Tests;

[TestClass]
public sealed class OfflineCirculationTests
{
    private const string Borrower = "10000000000002";
    private const string Rental = "20000000000006";

    [TestMethod]
    public async Task ReturnedRentalRejectsOfflineReplayAfterReconnectButOtherProfilesAndRestartsAcceptIt()
    {
        var checkout = Lend("11", Now.AddDays(-2), "Offline checkout");
        await using (var server = Start())
        {
            using (var first = Connect(server))
            {
                Reply(first.Login("demo", "demo", "WILLOW"), "941");
                Reply(first.Custom(checkout), "121");
                Reply(first.ItemCheckIn(Rental, Now.AddDays(-1), "WILLOW", itemProperties: "Returned copy"), "101");
            }

            using var reconnected = Connect(server);
            Reply(reconnected.Login("demo", "demo", "WILLOW"), "941");
            var replay = Reply(reconnected.Custom(checkout), "120");
            StringAssert.Contains(Field(replay, "AF"), "older than");
            var afterReturn = Lend("11", Now.AddHours(-1), "Later than the backdated return");
            StringAssert.Contains(Field(Reply(reconnected.Custom(afterReturn), "120"), "AF"), "older than");
            var returned = Reply(reconnected.ItemInformation(Rental), "1803");
            Assert.AreEqual("Returned copy", Field(returned, "CH"));
            Assert.IsEmpty(Fields(returned, "AH"));
            Assert.AreEqual("2.50", Field(Reply(reconnected.PatronStatus(Borrower, "2345"), "24"), "BV"));

            using var polaris = Connect(server, SipProfile.Polaris);
            Reply(polaris.Login("demo", "demo", "WILLOW"), "941");
            Assert.AreEqual("0.00", Field(Reply(polaris.PatronStatus(Borrower, "2345"), "24"), "BV"));
            Reply(polaris.Custom(checkout), "121");
        }

        await using var restarted = Start();
        using var fresh = Connect(restarted);
        Reply(fresh.Login("demo", "demo", "WILLOW"), "941");
        Reply(fresh.Custom(checkout), "121");
        Assert.AreEqual("2.50", Field(Reply(fresh.PatronStatus(Borrower, "2345"), "24"), "BV"));
    }

    [TestMethod]
    [DataRow(0, "same second")]
    [DataRow(1, "older than")]
    public async Task DelayedOfflineCheckinLeavesTheItemOnTheHoldShelf(int secondsBetweenScans, string reason)
    {
        await using var server = Start();
        using var client = Connect(server, SipProfile.Polaris);
        Reply(client.Login("demo", "demo"), "941");
        const string item = "20000000000007";
        var scanned = Now.AddDays(-1);
        var returned = scanned.AddHours(-1);
        var transfer = CheckIn(item, scanned, returned, "WILLOW", "In transit");

        Assert.AreEqual("01", Field(Reply(client.Custom(transfer), "101"), "CV"));
        var receipt = CheckIn(item, scanned.AddSeconds(secondsBetweenScans), returned, "MAIN", "On the shelf");
        Assert.AreEqual("02", Field(Reply(client.Custom(receipt), "101"), "CV"));
        StringAssert.Contains(Field(Reply(client.Custom(transfer), "100"), "AF"), reason);

        var shelf = Reply(client.ItemInformation(item), "1808");
        Assert.AreEqual("MAIN", Field(shelf, "AP"));
        Assert.AreEqual("On the shelf", Field(shelf, "CH"));
        Assert.AreEqual(returned.AddDays(5).ToSipString(), Field(shelf, "CM"));
        Assert.AreEqual(item, Field(Reply(client.PatronInformation(PatronBarcode, "1234", "hold", "2", "2"), "64"), "AS"));
    }

    [TestMethod]
    public async Task StaleReturnAndRenewalLeaveTheCurrentLoanAndFeesIntact()
    {
        await using var server = Start();
        using var client = Connect(server);
        Reply(client.Login("demo", "demo", "WILLOW"), "941");
        var borrowed = Now.AddDays(-1);
        var oldReturn = borrowed.AddDays(-1);
        Reply(client.Custom(Lend("11", oldReturn.AddDays(-1), "Earlier loan")), "121");
        Reply(client.Custom(CheckIn(Rental, oldReturn, oldReturn, "WILLOW", "Earlier return")), "101");
        var current = Reply(client.Custom(Lend("11", borrowed, "Current loan")), "121");

        var staleReturn = CheckIn(Rental, oldReturn, oldReturn, "MAIN", "Delayed return");
        StringAssert.Contains(Field(Reply(client.Custom(staleReturn), "100"), "AF"), "older than");
        StringAssert.Contains(Field(Reply(client.Custom(Lend("29", oldReturn, "Delayed renewal")), "300"), "AF"), "older than");

        var refused = Lend("29", borrowed.AddHours(2), "Invalid renewal", borrowed.AddDays(1));
        StringAssert.Contains(Field(Reply(client.Custom(refused), "300"), "AF"), "must advance the loan");
        var item = Reply(client.ItemInformation(Rental), "1804");
        Assert.AreEqual(Field(current, "AH"), Field(item, "AH"));
        Assert.AreEqual("Current loan", Field(item, "CH"));
        Assert.AreEqual("WILLOW", Field(item, "AP"));
        Assert.AreEqual("5.00", Field(Reply(client.PatronStatus(Borrower, "2345"), "24"), "BV"));

        Reply(client.Custom(Lend("29", borrowed.AddHours(1), "Valid renewal")), "301");
        Assert.AreEqual("7.50", Field(Reply(client.PatronStatus(Borrower, "2345"), "24"), "BV"));
    }

    [TestMethod]
    public async Task OfflineCheckinRejectsAReturnAfterTheScanWithoutChangingTheLoanOrFees()
    {
        await using var server = Start();
        using var client = Connect(server);
        Reply(client.Login("demo", "demo", "WILLOW"), "941");
        var scanned = Now.AddDays(-1);
        var due = scanned.AddHours(1);
        Reply(client.Custom(Lend("11", scanned.AddDays(-1), "Current loan", due)), "121");

        var refused = Reply(client.Custom(CheckIn(Rental, scanned, Now, "MAIN", "Invalid return")), "100");
        StringAssert.Contains(Field(refused, "AF"), "outside the loan period");
        var loan = Reply(client.ItemInformation(Rental), "1804");
        Assert.AreEqual(due.ToSipString(), Field(loan, "AH"));
        Assert.AreEqual("Current loan", Field(loan, "CH"));
        Assert.AreEqual("WILLOW", Field(loan, "AP"));
        Assert.AreEqual("2.50", Field(Reply(client.PatronStatus(Borrower, "2345"), "24"), "BV"));

        var corrected = Reply(client.Custom(CheckIn(Rental, scanned, scanned, "WILLOW", "Returned")), "101");
        Assert.IsEmpty(Fields(corrected, "AG"));
        Reply(client.ItemInformation(Rental), "1803");
    }

    [TestMethod]
    public async Task RenewAllUpdatesChronologyOnlyForRenewedLoansAndAllowsBackdatedReturns()
    {
        await using var server = Start();
        using var client = Connect(server);
        Reply(client.Login("demo", "demo", "WILLOW"), "941");
        const string renewed = "20000000000009";
        const string skipped = "20000000000007";
        var all = Reply(client.RenewAll("10000000000006", "Juniper6"), "66100010002");
        Assert.AreEqual(renewed, Field(all, "BM"));
        var item = Reply(client.ItemInformation(renewed), "1804");
        var returned = Now.AddDays(-2);
        var delayed = CheckIn(renewed, Now.AddDays(-1), returned, "WILLOW", "Delayed return");
        StringAssert.Contains(Field(Reply(client.Custom(delayed), "100"), "AF"), "older than");
        var stillBorrowed = Reply(client.ItemInformation(renewed), "1804");
        Assert.AreEqual(Field(item, "AH"), Field(stillBorrowed, "AH"));
        Assert.AreEqual(Field(item, "CH"), Field(stillBorrowed, "CH"));
        Reply(client.Custom(CheckIn(skipped, Now.AddDays(-1), returned, "MAIN", "Skipped loan returned")), "101");
        Reply(client.Custom(CheckIn(renewed, Now, returned, "WILLOW", "Backdated return")), "101");
        Reply(client.ItemInformation(renewed), "1803");
    }

    [TestMethod]
    public async Task ConcurrentOfflineCopiesChargeOnceAndDistinctSameSecondActionsCanProceed()
    {
        await using var server = Start();
        using var first = Connect(server);
        using var second = Connect(server);
        Reply(first.Login("demo", "demo", "WILLOW"), "941");
        Reply(second.Login("demo", "demo", "WILLOW"), "941");
        var date = Now.AddHours(-1);
        var checkout = Lend("11", date, "Offline checkout");
        var results = await Task.WhenAll(Task.Run(() => first.Custom(checkout)), Task.Run(() => second.Custom(checkout)));
        var responses = results.Select(result => Reply(result, "12")).ToArray();
        Assert.HasCount(1, responses.Where(response => response[2] == '1').ToArray());
        StringAssert.Contains(Field(responses.Single(response => response[2] == '0'), "AF"), "same second");
        Assert.AreEqual("2.50", Field(Reply(first.PatronStatus(Borrower, "2345"), "24"), "BV"));

        Reply(second.Custom(Lend("29", date, "Offline renewal")), "301");
        var checkin = CheckIn(Rental, date, date, "WILLOW", "Offline checkin");
        Reply(first.Custom(checkin), "101");
        StringAssert.Contains(Field(Reply(second.Custom(checkout), "120"), "AF"), "same second");
        var repeatedReturn = CheckIn(Rental, date, date, "MAIN", "Same-second reroute");
        StringAssert.Contains(Field(Reply(second.Custom(repeatedReturn), "100"), "AF"), "same second");
        var item = Reply(second.ItemInformation(Rental), "1803");
        Assert.AreEqual("Offline checkin", Field(item, "CH"));
        Assert.AreEqual("WILLOW", Field(item, "AP"));
        Assert.AreEqual("5.00", Field(Reply(second.PatronStatus(Borrower, "2345"), "24"), "BV"));
        Reply(second.Custom(Lend("11", date.AddSeconds(1), "New offline checkout")), "121");
    }

    [TestMethod]
    public async Task OnlineReturnKeepsTheCirculationTimeOfAnAcceptedOfflineReportFromAClockThatIsAhead()
    {
        await using var server = Start();
        using var client = Connect(server);
        Reply(client.Login("demo", "demo", "WILLOW"), "941");
        var scanned = Now.AddMinutes(2);
        var checkout = Lend("11", scanned, "Offline checkout");
        Reply(client.Custom(checkout), "121");
        Reply(client.ItemCheckIn(Rental, scanned, "WILLOW"), "101");
        StringAssert.Contains(Field(Reply(client.Custom(checkout), "120"), "AF"), "same second");
        Reply(client.ItemInformation(Rental), "1803");
        Assert.AreEqual("2.50", Field(Reply(client.PatronStatus(Borrower, "2345"), "24"), "BV"));
    }

    private static string Lend(string code, DateTime scanned, string properties, DateTime? due = null) =>
        $"{code}YY{scanned.ToSipString()}{due?.ToSipString() ?? new string(' ', 18)}AODEMO|AA{Borrower}|AB{Rental}|AD2345|CH{properties}|";

    private static string CheckIn(string item, DateTime scanned, DateTime returned, string branch, string properties) =>
        $"09Y{scanned.ToSipString()}{returned.ToSipString()}AODEMO|AB{item}|AP{branch}|CH{properties}|";
}
