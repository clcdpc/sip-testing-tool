using Clc.Sip.Helpers;
using static Clc.Sip.MockServer.Tests.Fixture;

namespace Clc.Sip.MockServer.Tests;

[TestClass]
public sealed class CirculationTests
{
    private const string EmptyPatron = "10000000000002";
    private const string MixedPatron = "10000000000006";
    private const string RentalItem = "20000000000006";

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task ExistingClientChecksOutRenewsAndChecksInOnOneConnection(bool polaris)
    {
        await using var server = Start();
        using var client = Connect(server, polaris ? SipProfile.Polaris : SipProfile.Standard);
        Reply(client.Login("demo", "demo", "MAIN"), "941");
        Reply(client.AcsStatus(), "98YYYYNY");
        Reply(client.ItemInformation(ItemBarcode), "1803");

        const string due = "20261101    160000";
        var checkout = Reply(client.ItemCheckOut(PatronBarcode, "1234", ItemBarcode,
            new DateTime(2026, 11, 1, 16, 0, 0), itemProperties: "Jacket intact", terminalPassword: "desk"), "121NNY");
        Assert.AreEqual(due, Field(checkout, "AH"));
        var item = Reply(client.ItemInformation(ItemBarcode), "1804");
        Assert.AreEqual("Jacket intact", Field(item, "CH"));
        Assert.AreEqual(due, Field(item, "AH"));
        var account = Reply(client.PatronInformation(PatronBarcode, "1234", "charged"), "64");
        Assert.AreEqual("0004", SipLogFields.DescribeMessage(account).Fields.Single(field => field.Name == "Charged items count").Value);
        CollectionAssert.AreEqual(new[] { ItemBarcode, "20000000000002", "20000000000003", "20000000000008" },
            Fields(account, "AU").Select(field => field.Value).ToArray());

        var noRenew = Reply(client.ItemCheckOut(PatronBarcode, "1234", ItemBarcode, renewalOk: "N"), "120Y");
        StringAssert.Contains(Field(noRenew, "AF"), "Terminal renewals are disabled");
        var shortRenew = Reply(client.Renew(PatronBarcode, "1234", Now.AddDays(1), ItemBarcode), "300Y");
        StringAssert.Contains(Field(shortRenew, "AF"), "must advance the loan");
        var renew = Reply(client.Renew(PatronBarcode, "1234", null, "", title: "The Glass Orchard", thirdPartyAllowed: "N"), "301YNY");
        Assert.AreEqual("20261122    160000", Field(renew, "AH"));
        Assert.AreEqual(Field(renew, "AH"), Field(Reply(client.ItemInformation(ItemBarcode), "1804"), "AH"));
        StringAssert.Contains(Field(Reply(client.Renew(PatronBarcode, "1234", null, ItemBarcode), "300Y"), "AF"), "not eligible");

        Reply(client.ItemCheckIn(ItemBarcode, Now, itemProperties: "New jacket"), "101YNN");
        var returned = Reply(client.ItemInformation(ItemBarcode), "1803");
        Assert.AreEqual("New jacket", Field(returned, "CH"));
        Assert.IsEmpty(Fields(returned, "AH"));
        account = Reply(client.PatronInformation(PatronBarcode, "1234", "charged"), "64");
        Assert.DoesNotContain(ItemBarcode, Fields(account, "AU").Select(field => field.Value));
        Reply(client.EndSession(PatronBarcode, "1234"), "36Y");
        Reply(client.AcsStatus(), "98Y");
    }

    [TestMethod]
    public async Task LoginPatronAndItemRejectionsLeaveTheLibraryUnchangedAndKeepCredentialsOutOfLogs()
    {
        using var log = new StringWriter();
        await using var server = Start(log: log);
        using var client = Connect(server);
        Reply(client.Login("demo", "wrong-login-secret"), "940");
        StringAssert.Contains(Field(Reply(client.ItemInformation(ItemBarcode), "1801"), "AF"), "Log in");
        Reply(client.Login("demo", "demo"), "941");
        Reply(client.AcsStatus(), "98Y");

        var unknown = Reply(client.PatronStatus("no-such-patron", "1234"), "24YYYY");
        Assert.AreEqual("N", Field(unknown, "BL"));
        Assert.AreEqual("N", Field(unknown, "CQ"));
        var wrongPin = Reply(client.PatronInformation(PatronBarcode, "wrong-pin-secret", "fine"), "64YYYY");
        Assert.AreEqual("Y", Field(wrongPin, "BL"));
        Assert.AreEqual("N", Field(wrongPin, "CQ"));
        Assert.AreEqual("", Field(wrongPin, "AE"));
        Assert.IsEmpty(Fields(wrongPin, "AV"));
        StringAssert.Contains(Field(wrongPin, "AF"), "Incorrect patron PIN");
        var valid = Reply(client.PatronStatus(EmptyPatron, "2345", languageCode: "003"), "24              003");
        Assert.AreEqual("Y", Field(valid, "CQ"));

        const string expiredPatron = "10000000000003";
        var expired = Reply(client.PatronStatus(expiredPatron, "3456"), "24YYYY ");
        Assert.AreEqual("Y", Field(expired, "BL"));
        Assert.AreEqual("Y", Field(expired, "CQ"));
        StringAssert.Contains(Field(expired, "AF"), "expired");
        StringAssert.Contains(Field(Reply(client.ItemCheckOut(expiredPatron, "3456", ItemBarcode), "120"), "AF"), "expired");

        StringAssert.Contains(Field(Reply(client.ItemInformation("no-such-item"), "1801"), "AF"), "Unknown item");
        Reply(client.ItemInformation("20000000000005"), "1813");
        StringAssert.Contains(Field(Reply(client.ItemCheckOut(PatronBarcode, "1234", "20000000000005"), "120"), "AF"), "missing");
        StringAssert.Contains(Field(Reply(client.ItemCheckOut(EmptyPatron, "2345", "20000000000004"), "120"), "AF"), "unavailable");
        StringAssert.Contains(Field(Reply(client.ItemCheckOut(PatronBarcode, "1234", ItemBarcode, cancel: "Y"), "120"), "AF"), "Cancellation");
        StringAssert.Contains(Field(Reply(client.ItemCheckOut(PatronBarcode, "1234", ItemBarcode, terminalPassword: "wrong-terminal-secret"), "120"), "AF"), "Incorrect terminal password");
        Reply(client.ItemInformation(ItemBarcode), "1803");
        var transcript = log.ToString();
        StringAssert.Contains(transcript, "[Standard] SIP 11 rejected");
        Assert.DoesNotContain("wrong-login-secret", transcript);
        Assert.DoesNotContain("wrong-pin-secret", transcript);
        Assert.DoesNotContain("wrong-terminal-secret", transcript);
    }

    [TestMethod]
    [DataRow("10000000000004", "4567", "blocked", false)]
    [DataRow("10000000000007", "6789", "reported lost", true)]
    public async Task BlockedAndLostCardsDenyCirculationWithDistinctStatusFlags(string patron, string pin, string issue, bool lost)
    {
        await using var server = Start();
        using var client = Connect(server);
        Reply(client.Login("demo", "demo"), "941");

        foreach (var response in new[]
        {
            Reply(client.PatronStatus(patron, pin), "24"),
            Reply(client.PatronInformation(patron, pin, "none"), "64")
        })
        {
            var flags = SipLogFields.DescribeMessage(response).Fields.Single(field => field.Name == "Patron status").Children!;
            CollectionAssert.AreEqual(new[]
            {
                ("Borrowing privileges denied", "SET (Y)"), ("Renewal privileges denied", "SET (Y)"),
                ("Recall privileges denied", "SET (Y)"), ("Hold privileges denied", "SET (Y)"),
                ("Card reported lost", lost ? "SET (Y)" : "Not set (space)")
            }, flags.Take(5).Select(flag => (flag.Description, flag.Meaning)).ToArray());
            Assert.AreEqual("Y", Field(response, "BL"));
            Assert.AreEqual("Y", Field(response, "CQ"));
            StringAssert.Contains(Field(response, "AF"), issue);
        }

        StringAssert.Contains(Field(Reply(client.ItemCheckOut(patron, pin, ItemBarcode), "120"), "AF"), issue);
        StringAssert.Contains(Field(Reply(client.Renew(patron, pin, null, ItemBarcode), "300"), "AF"), issue);
        StringAssert.Contains(Field(Reply(client.RenewAll(patron, pin), "660"), "AF"), issue);
        Reply(client.ItemInformation(ItemBarcode), "1803");
    }

    [TestMethod]
    public async Task SummaryCountsAndInclusiveRangesAreIndependentOfDetails()
    {
        await using var server = Start();
        foreach (var profile in server.Ports.Keys)
        {
            using var client = Connect(server, profile);
            Reply(client.Login("demo", "demo"), "941");
            var noLists = Reply(client.PatronInformation(PatronBarcode, "1234", "none"), $"64              000{Date}000100010003000200000001");
            foreach (var code in new[] { "AS", "AT", "AU", "AV", "BU", "CD" })
            {
                Assert.IsEmpty(Fields(noLists, code));
            }

            var secondLoan = Reply(client.PatronInformation(PatronBarcode, "1234", "charged", "2", "2"), "64");
            Assert.AreEqual("20000000000003", Field(secondLoan, "AU"));
            var withoutEnd = Reply(client.PatronInformation(PatronBarcode, "1234", "charged", "2", ""), "64");
            Assert.HasCount(profile == SipProfile.Standard ? 2 : 0, Fields(withoutEnd, "AU"));
            var invalid = Reply(client.PatronInformation(PatronBarcode, "1234", "charged", "5", "2"), "64");
            StringAssert.Contains(Field(invalid, "AF"), "Invalid patron information range");
            Assert.IsEmpty(Fields(invalid, "AU"));
            foreach (var (summary, code, item) in new[]
            {
                ("hold", "AS", "20000000000004"), ("overdue", "AT", "20000000000003"), ("unavail", "CD", "20000000000007")
            })
            {
                Assert.AreEqual(item, Field(Reply(client.PatronInformation(PatronBarcode, "1234", summary), "64"), code));
            }
            Assert.AreEqual("20000000000010", Field(Reply(client.PatronInformation(MixedPatron, "Juniper6", "recall"), "64"), "BU"));
        }
    }

    [TestMethod]
    public async Task RenewAllUpdatesEligibleLoansAndLeavesRecalledAndHeldLoansAlone()
    {
        await using var server = Start();
        using var client = Connect(server);
        Reply(client.Login("demo", "demo"), "941");
        var forHold = Field(Reply(client.ItemInformation("20000000000007"), "1804"), "AH");
        var renewable = Field(Reply(client.ItemInformation("20000000000009"), "1804"), "AH");
        var recalled = Field(Reply(client.ItemInformation("20000000000010"), "1807"), "AH");
        var all = Reply(client.RenewAll(MixedPatron, "Juniper6"), "66100010002");
        Assert.AreEqual("20000000000009", Field(all, "BM"));
        CollectionAssert.AreEqual(new[] { "20000000000007 Another patron is waiting for this item.", "20000000000010 Item is not eligible for another renewal." },
            Fields(all, "BN").Select(field => field.Value).ToArray());
        Assert.AreEqual(forHold, Field(Reply(client.ItemInformation("20000000000007"), "1804"), "AH"));
        Assert.AreNotEqual(renewable, Field(Reply(client.ItemInformation("20000000000009"), "1804"), "AH"));
        Assert.AreEqual(recalled, Field(Reply(client.ItemInformation("20000000000010"), "1807"), "AH"));
        Reply(client.RenewAll(MixedPatron, "Juniper6"), "66000000003");
        Reply(client.RenewAll(EmptyPatron, "2345"), "66000000000");
    }

    [TestMethod]
    public async Task RenewAndRenewAllEnforceTheSameDueDateLimitBeforeChargingRentalFees()
    {
        await using var server = Start();
        using var client = Connect(server);
        Reply(client.Login("demo", "demo", "WILLOW"), "941");

        const string eligibleItem = "20000000000011";
        var maxDue = Now.AddYears(1);
        var rentalDue = maxDue.AddDays(-20);
        Reply(client.ItemCheckOut(EmptyPatron, "2345", RentalItem, rentalDue, feeAcknowledged: "Y"), "121");
        Reply(client.ItemCheckOut(EmptyPatron, "2345", eligibleItem, maxDue.AddDays(-21)), "121");

        var individual = Reply(client.Renew(EmptyPatron, "2345", null, RentalItem, feeAcknowledged: "Y"), "300Y");
        var reason = Field(individual, "AF");
        StringAssert.Contains(reason, "within the next year");
        Assert.AreEqual(rentalDue.ToSipString(), Field(Reply(client.ItemInformation(RentalItem), "1804"), "AH"));
        Assert.AreEqual("2.50", Field(Reply(client.PatronStatus(EmptyPatron, "2345"), "24"), "BV"));

        var all = Reply(client.RenewAll(EmptyPatron, "2345", "Y"), "66100010001");
        Assert.AreEqual(eligibleItem, Field(all, "BM"));
        Assert.AreEqual(RentalItem + " " + reason, Field(all, "BN"));
        Assert.AreEqual(maxDue.ToSipString(), Field(Reply(client.ItemInformation(eligibleItem), "1804"), "AH"));
        Assert.AreEqual(rentalDue.ToSipString(), Field(Reply(client.ItemInformation(RentalItem), "1804"), "AH"));
        Assert.AreEqual("2.50", Field(Reply(client.PatronStatus(EmptyPatron, "2345"), "24"), "BV"));

        var renewed = Reply(client.Renew(EmptyPatron, "2345", maxDue, RentalItem, feeAcknowledged: "Y"), "301Y");
        Assert.AreEqual(maxDue.ToSipString(), Field(renewed, "AH"));
        var feeType = Fields(renewed, "BT").Single();
        Assert.AreEqual(("06", "Rental."), (feeType.Value, feeType.Meaning));
        Assert.AreEqual("5.00", Field(Reply(client.PatronStatus(EmptyPatron, "2345"), "24"), "BV"));
    }

    [TestMethod]
    public async Task RentalAcknowledgementAndOfflineReturnDatesAffectFees()
    {
        await using var server = Start();
        using var client = Connect(server);
        Reply(client.Login("demo", "demo", "WILLOW"), "941");
        var item = Reply(client.ItemInformation(RentalItem), "1803");
        var itemFeeType = SipLogFields.DescribeMessage(item).Fields.Single(field => field.Name == "Fee type");
        Assert.AreEqual(("06", "Rental."), (itemFeeType.Value, itemFeeType.Meaning));
        var refused = Reply(client.ItemCheckOut(EmptyPatron, "2345", RentalItem), "120NYN");
        StringAssert.Contains(Field(refused, "AF"), "Acknowledge the rental fee");
        Assert.AreEqual("2.50", Field(refused, "BV"));
        Assert.AreEqual("0.00", Field(Reply(client.PatronStatus(EmptyPatron, "2345"), "24"), "BV"));
        var checkout = Reply(client.ItemCheckOut(EmptyPatron, "2345", RentalItem, feeAcknowledged: "Y"), "121NYY");
        var checkoutFeeType = Fields(checkout, "BT").Single();
        Assert.AreEqual(("06", "Rental."), (checkoutFeeType.Value, checkoutFeeType.Meaning));
        StringAssert.Contains(Field(Reply(client.Renew(EmptyPatron, "2345", null, RentalItem, thirdPartyAllowed: "N"), "300"), "AF"), "Acknowledge");
        Reply(client.RenewAll(EmptyPatron, "2345", "Y"), "66100010000");
        Reply(client.FeePaid(5, 0, 2.50m, EmptyPatron, "2345"), "38N");
        Assert.AreEqual("5.00", Field(Reply(client.PatronStatus(EmptyPatron, "2345"), "24"), "BV"));
        Reply(client.FeePaid(6, 0, 5.00m, EmptyPatron, "2345"), "38Y");
        Assert.AreEqual("0.00", Field(Reply(client.PatronStatus(EmptyPatron, "2345"), "24"), "BV"));

        const string earlier = "20261008    090000";
        const string historicalDue = "20261018    170000";
        Reply(client.Custom($"11NY{earlier}{historicalDue}AODEMO|AA{PatronBarcode}|AB{ItemBarcode}|AD1234|BOY|"), "121N");
        Assert.AreEqual(historicalDue, Field(Reply(client.ItemInformation(ItemBarcode), "1804"), "AH"));
        Reply(client.ItemCheckIn(ItemBarcode, Now.AddDays(-3), noBlock: "Y"), "101YNN");
        Assert.AreEqual("20.89", Field(Reply(client.PatronStatus(PatronBarcode, "1234"), "24"), "BV"));
        var lateReturn = Reply(client.ItemCheckIn("20000000000003", Now, returnLocation: "WILLOW"), "101YNN");
        StringAssert.Contains(Field(lateReturn, "AG"), "$0.50");
        Assert.AreEqual("21.39", Field(Reply(client.PatronStatus(PatronBarcode, "1234"), "24"), "BV"));
        Reply(client.FeePaid(4, 0, 5.50m, PatronBarcode, "1234", feeIdentifier: "2516041"), "38Y");
        var remaining = Reply(client.PatronInformation(PatronBarcode, "1234", "fine"), "64");
        Assert.AreEqual("Replacement charge $15.89", Field(remaining, "AV"));
    }

    [TestMethod]
    public async Task PaymentValidationAndTransactionIdsProtectBalances()
    {
        await using var server = Start();
        using var client = Connect(server);
        Reply(client.Login("demo", "demo"), "941");
        var standardFines = Reply(client.PatronInformation(PatronBarcode, "1234", "fine"), "64");
        CollectionAssert.AreEqual(new[] { "Overdue charge $5.00", "Replacement charge $15.89" }, Fields(standardFines, "AV").Select(field => field.Value).ToArray());
        Assert.IsTrue(Fields(standardFines, "AV").All(field => field.Children is null));
        foreach (var amount in new[] { 0m, 0.001m, 5.01m })
        {
            Reply(client.FeePaid(4, 0, amount, PatronBarcode, "1234", feeIdentifier: "2516041"), "38N");
        }
        foreach (var feeType in new[] { 0, 10 })
        {
            var invalid = Reply(client.FeePaid(feeType, 0, 1m, PatronBarcode, "1234"), "38N");
            StringAssert.Contains(Field(invalid, "AF"), "supported fee and payment type");
        }
        Reply(client.FeePaid(3, 0, 1m, PatronBarcode, "1234"), "38N");
        Reply(client.FeePaid(6, 0, 1m, PatronBarcode, "1234", feeIdentifier: "2516042"), "38N");
        Reply(client.FeePaid(7, 0, 1m, PatronBarcode, "1234", feeIdentifier: "2516041"), "38N");
        Reply(client.FeePaid(4, 0, 1m, PatronBarcode, "1234", currencyType: "EUR"), "38N");
        Reply(client.FeePaid(4, 99, 1m, PatronBarcode, "1234"), "38N");
        var afterRejections = Reply(client.PatronInformation(PatronBarcode, "1234", "fine"), "64");
        Assert.AreEqual("20.89", Field(afterRejections, "BV"));
        CollectionAssert.AreEqual(Fields(standardFines, "AV").Select(field => field.Value).ToArray(),
            Fields(afterRejections, "AV").Select(field => field.Value).ToArray());

        var paid = client.FeePaid(4, 2, 2m, PatronBarcode, "1234", feeIdentifier: "2516041", transactionId: "pay-once");
        var overdueType = SipLogFields.DescribeMessage(paid.Message).Fields.Single(field => field.Name == "Fee type");
        Assert.AreEqual(("04", "Overdue."), (overdueType.Value, overdueType.Meaning));
        Assert.AreEqual("pay-once", Field(Reply(paid, "38Y"), "BK"));
        using var other = Connect(server);
        Reply(other.Login("demo", "demo"), "941");
        StringAssert.Contains(Field(Reply(other.FeePaid(4, 2, 2m, PatronBarcode, "1234", feeIdentifier: "2516041", transactionId: "pay-once"), "38Y"), "AF"), "already applied");
        Reply(other.FeePaid(4, 2, 3m, PatronBarcode, "1234", feeIdentifier: "2516041", transactionId: "pay-once"), "38N");
        Assert.AreEqual("18.89", Field(Reply(client.PatronStatus(PatronBarcode, "1234"), "24"), "BV"));

        var replacement = client.FeePaid(7, 0, 7.89m, PatronBarcode, "1234");
        var replacementType = SipLogFields.DescribeMessage(replacement.Message).Fields.Single(field => field.Name == "Fee type");
        Assert.AreEqual(("07", "Replacement."), (replacementType.Value, replacementType.Meaning));
        Reply(replacement, "38Y");
        var remaining = Reply(client.PatronInformation(PatronBarcode, "1234", "fine"), "64");
        CollectionAssert.AreEqual(new[] { "Overdue charge $3.00", "Replacement charge $8.00" },
            Fields(remaining, "AV").Select(field => field.Value).ToArray());
        Reply(client.FeePaid(1, 0, 11m, PatronBarcode, "1234"), "38Y");
        var cleared = Reply(client.PatronInformation(PatronBarcode, "1234", "fine"), "64");
        Assert.AreEqual("0.00", Field(cleared, "BV"));
        Assert.IsEmpty(Fields(cleared, "AV"));
    }

    [TestMethod]
    public async Task ConcurrentCheckoutsHaveOneWinnerAndOtherProfilesAndRestartsUseFreshSeedState()
    {
        await using (var server = Start())
        {
            using var first = Connect(server);
            using var second = Connect(server);
            Reply(first.Login("demo", "demo"), "941");
            Reply(second.Login("demo", "demo"), "941");
            var transactions = await Task.WhenAll(Task.Run(() => first.ItemCheckOut(PatronBarcode, "1234", ItemBarcode)),
                Task.Run(() => second.ItemCheckOut(EmptyPatron, "2345", ItemBarcode)));
            Assert.HasCount(1, transactions.Where(transaction => Reply(transaction, "12")[2] == '1').ToArray());
            Assert.AreEqual("Item is already checked out.", Field(transactions.Single(transaction => transaction.Response[2] == '0').Response, "AF"));

            using var polaris = Connect(server, SipProfile.Polaris);
            Reply(polaris.Login("demo", "demo"), "941");
            Reply(polaris.ItemInformation(ItemBarcode), "1803");
            Reply(polaris.ItemCheckOut(PatronBarcode, "1234", ItemBarcode), "121N");
            Reply(first.ItemInformation(ItemBarcode), "1804");
        }
        await using var restarted = Start();
        foreach (var profile in restarted.Ports.Keys)
        {
            using var client = Connect(restarted, profile);
            Reply(client.Login("demo", "demo"), "941");
            Reply(client.ItemInformation(ItemBarcode), "1803");
            Assert.AreEqual("20.89", Field(Reply(client.PatronStatus(PatronBarcode, "1234"), "24"), "BV"));
        }
    }
}
