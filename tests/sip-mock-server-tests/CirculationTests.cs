using Clc.Sip.Helpers;
using static Clc.Sip.MockServer.Tests.Fixture;

namespace Clc.Sip.MockServer.Tests;

[TestClass]
public sealed class CirculationTests
{
    private const string EmptyPatron = "10000000000002";
    private const string MixedPatron = "10000000000006";
    private const string RentalItem = "20000000000006";
    private const string BorrowingDenied = "Borrowing privileges denied";
    private const string RenewalDenied = "Renewal privileges denied";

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
        await using var server = Start(EphemeralPorts with { StrictAuth = true }, log: log);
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
    [DataRow("10000000000003", "3456", "expired", false)]
    [DataRow("10000000000004", "4567", "blocked", false)]
    [DataRow("10000000000007", "6789", "reported lost", true)]
    public async Task RegistrationRestrictionsDenyCirculationWithDistinctStatusFlags(string patron, string pin, string issue, bool lost)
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
        var report = $"11NY{Date}{new string(' ', 18)}AODEMO|AA{patron}|AB{ItemBarcode}|AD{pin}|";
        StringAssert.Contains(Field(Reply(client.Custom(report), "120"), "AF"), issue);
        StringAssert.Contains(Field(Reply(client.Renew(patron, pin, null, ItemBarcode), "300"), "AF"), issue);
        var renewAll = Reply(client.RenewAll(patron, pin), "66000000000");
        StringAssert.Contains(Field(renewAll, "AF"), issue);
        Assert.IsEmpty(Fields(renewAll, "BM"));
        Assert.IsEmpty(Fields(renewAll, "BN"));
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
        AssertPatronFlags(PatronReplies(client, MixedPatron, "Juniper6"), "Overdue recall");
        StringAssert.Contains(Field(Reply(client.Renew(MixedPatron, "Juniper6", null, "20000000000010"), "300Y"), "AF"), "not eligible");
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
    public async Task CheckoutLimitDeniesOnlineBorrowingWhileOfflineReportsAndRenewalsSucceed()
    {
        await using var server = Start();
        using var client = Connect(server);
        Reply(client.Login("demo", "demo", "WILLOW"), "941");
        AssertPatronFlags(PatronReplies(client, PatronBarcode, "1234"));
        Reply(client.ItemCheckOut(PatronBarcode, "1234", ItemBarcode), "121");
        Reply(client.ItemCheckOut(PatronBarcode, "1234", "20000000000004"), "121");
        AssertPatronFlags(PatronReplies(client, PatronBarcode, "1234"));

        Reply(client.ItemCheckOut(PatronBarcode, "1234", RentalItem, feeAcknowledged: "Y"), "121");
        AssertPatronFlags(PatronReplies(client, PatronBarcode, "1234"), BorrowingDenied, "Too many items checked out");
        const string available = "20000000000011";
        const string existing = "20000000000002";
        Assert.AreEqual("Checkout limit reached.", Field(Reply(client.ItemCheckOut(PatronBarcode, "1234", available), "120"), "AF"));
        Reply(client.Renew(PatronBarcode, "1234", null, existing), "301Y");
        Reply(client.RenewAll(PatronBarcode, "1234", "Y"), "66100040002");

        var scanned = Now.AddMinutes(-1).ToSipString();
        var report = $"11NY{scanned}{new string(' ', 18)}AODEMO|AA{PatronBarcode}|AB{available}|AD1234|";
        Reply(client.Custom(report), "121");
        Reply(client.ItemInformation(available), "1804");
        Assert.AreEqual(PatronBarcode, Field(Reply(client.ItemCheckIn(available, Now, returnLocation: "WILLOW"), "101"), "AA"));
        Reply(client.ItemCheckIn(ItemBarcode, Now, returnLocation: "MAIN"), "101");
        AssertPatronFlags(PatronReplies(client, PatronBarcode, "1234"));
        Reply(client.ItemCheckOut(PatronBarcode, "1234", available), "121");
    }

    [TestMethod]
    public async Task RenewAllReportsEveryOutstandingLoanWhenOverdueLimitIsReached()
    {
        await using var server = Start();
        using var client = Connect(server);
        Reply(client.Login("demo", "demo", "WILLOW"), "941");
        string[] items = [ItemBarcode, RentalItem, "20000000000011"];
        var transactionDate = Now.AddDays(-10).ToSipString();
        var due = Now.AddDays(-1).ToSipString();
        foreach (var item in items)
        {
            if (item == items[^1])
            {
                AssertPatronFlags(PatronReplies(client, EmptyPatron, "2345"));
            }
            Reply(client.Custom($"11NY{transactionDate}{due}AODEMO|AA{EmptyPatron}|AB{item}|AD2345|"), "121");
        }

        const string reason = "Too many overdue items.";
        AssertPatronFlags(PatronReplies(client, EmptyPatron, "2345"), BorrowingDenied, RenewalDenied, "Too many overdue items");
        Assert.AreEqual(reason, Field(Reply(client.ItemCheckOut(EmptyPatron, "2345", "20000000000004"), "120"), "AF"));
        Assert.AreEqual(reason, Field(Reply(client.Renew(EmptyPatron, "2345", null, items[^1]), "300Y"), "AF"));
        AssertRenewAllRefusal(client, EmptyPatron, "2345", "Y", reason, items);

        var report = $"29YY{Date}{new string(' ', 18)}AODEMO|AA{EmptyPatron}|AB{ItemBarcode}|AD2345|";
        Reply(client.Custom(report), "301Y");
        Reply(client.ItemCheckIn(ItemBarcode, Now, returnLocation: "MAIN"), "101");
        AssertPatronFlags(PatronReplies(client, EmptyPatron, "2345"));
        Reply(client.ItemCheckOut(EmptyPatron, "2345", ItemBarcode), "121");
        Reply(client.Renew(EmptyPatron, "2345", null, items[^1]), "301Y");
        Reply(client.RenewAll(EmptyPatron, "2345", "Y"), "66100020001");
    }

    [TestMethod]
    public async Task RenewAllReportsEveryOutstandingLoanWhenFeeLimitIsReached()
    {
        await using var server = Start(EphemeralPorts with { StrictAuth = true });
        using var client = Connect(server);
        Reply(client.Login("demo", "demo", "WILLOW"), "941");
        for (var attempt = 0; attempt < 4; attempt++)
        {
            if (attempt > 0)
            {
                Reply(client.ItemCheckIn(RentalItem, Now, returnLocation: "WILLOW"), "101");
            }
            Reply(client.ItemCheckOut(PatronBarcode, "1234", RentalItem, feeAcknowledged: "Y"), "121");
        }

        const string existing = "20000000000002";
        const string reason = "Outstanding fees exceed the circulation limit.";
        string[] items = [existing, "20000000000003", RentalItem, "20000000000008"];
        Assert.AreEqual("30.89", Field(Reply(client.PatronStatus(PatronBarcode, "1234"), "24"), "BV"));
        AssertRenewAllRefusal(client, PatronBarcode, "1234", "Y", reason, items);

        Reply(client.FeePaid(1, 0, 0.89m, PatronBarcode, "1234"), "38Y");
        var atLimit = PatronReplies(client, PatronBarcode, "1234");
        AssertPatronFlags(atLimit, BorrowingDenied, RenewalDenied, "Excessive outstanding fees");
        Assert.IsTrue(atLimit.All(response => Field(response, "BV") == "30.00"));
        AssertPatronFlags(PatronReplies(client, PatronBarcode, "wrong"), BorrowingDenied, RenewalDenied, "Recall privileges denied", "Hold privileges denied");
        Assert.AreEqual(reason, Field(Reply(client.ItemCheckOut(PatronBarcode, "1234", ItemBarcode), "120"), "AF"));
        Assert.AreEqual(reason, Field(Reply(client.Renew(PatronBarcode, "1234", null, existing), "300Y"), "AF"));
        AssertRenewAllRefusal(client, PatronBarcode, "1234", "Y", reason, items);

        Reply(client.FeePaid(1, 0, 0.01m, PatronBarcode, "1234"), "38Y");
        var below = PatronReplies(client, PatronBarcode, "1234");
        AssertPatronFlags(below);
        Assert.IsTrue(below.All(response => Field(response, "BV") == "29.99"));
        Reply(client.ItemCheckOut(PatronBarcode, "1234", ItemBarcode), "121");
        Reply(client.Renew(PatronBarcode, "1234", null, existing), "301Y");
        Reply(client.RenewAll(PatronBarcode, "1234"), "66100020003");
    }

    [TestMethod]
    public async Task RentalOnlyBalanceSetsTheOutstandingFeesFlag()
    {
        await using var server = Start();
        using var client = Connect(server);
        Reply(client.Login("demo", "demo", "WILLOW"), "941");
        for (var attempt = 0; attempt < 12; attempt++)
        {
            Reply(client.ItemCheckOut(EmptyPatron, "2345", RentalItem, feeAcknowledged: "Y"), "121");
            Reply(client.ItemCheckIn(RentalItem, Now, returnLocation: "WILLOW"), "101");
        }

        var responses = PatronReplies(client, EmptyPatron, "2345");
        AssertPatronFlags(responses, BorrowingDenied, RenewalDenied, "Excessive outstanding fees");
        Assert.IsTrue(responses.All(response => Field(response, "BV") == "30.00"));
        var report = $"11NY{Date}{new string(' ', 18)}AODEMO|AA{EmptyPatron}|AB{ItemBarcode}|AD2345|";
        Reply(client.Custom(report), "121");
    }

    [TestMethod]
    public async Task RenewAllReportsAuthenticatedLoansForInvalidAcknowledgementAndExpiredRegistration()
    {
        var clock = new TestClock();
        await using var server = Start(clock: clock);
        using var client = Connect(server);
        Reply(client.Login("demo", "demo", "WILLOW"), "941");
        Reply(client.ItemCheckOut(EmptyPatron, "2345", RentalItem, feeAcknowledged: "Y"), "121");

        AssertRenewAllRefusal(client, EmptyPatron, "2345", "X", "Invalid fee acknowledgement flag.", [RentalItem]);
        clock.Current = Now.AddYears(1).AddDays(1);
        AssertRenewAllRefusal(client, EmptyPatron, "2345", "Y", "Patron registration has expired.", [RentalItem]);
    }

    [TestMethod]
    [DataRow(false, PatronBarcode, "1234", "", "Log in to the mock server first.")]
    [DataRow(true, PatronBarcode, "wrong", "", "Incorrect patron PIN or password.")]
    [DataRow(true, "10000000000007", "wrong", "", "Incorrect patron PIN or password.")]
    [DataRow(true, "unknown", "1234", "", "Unknown patron.")]
    [DataRow(true, PatronBarcode, "1234", "wrong", "Incorrect terminal password.")]
    public async Task RenewAllWithholdsLoanDetailsWhenAuthenticationFails(bool login, string patron, string pin, string terminalPassword, string reason)
    {
        await using var server = Start(EphemeralPorts with { StrictAuth = true });
        using var client = Connect(server);
        if (login)
        {
            Reply(client.Login("demo", "demo"), "941");
        }

        var responses = PatronReplies(client, patron, pin, terminalPassword);
        AssertPatronFlags(responses, BorrowingDenied, RenewalDenied, "Recall privileges denied", "Hold privileges denied");
        foreach (var response in responses)
        {
            Assert.AreEqual("N", Field(response, "CQ"));
            Assert.AreEqual("", Field(response, "AE"));
            Assert.AreEqual(reason, Field(response, "AF"));
            Assert.IsEmpty(Fields(response, "BV"));
            Assert.IsEmpty(Fields(response, "AV"));
        }
        var refusal = Reply(client.RenewAll(patron, pin, terminalPassword: terminalPassword), "66000000000");
        Assert.AreEqual(reason, Field(refusal, "AF"));
        Assert.IsEmpty(Fields(refusal, "BM"));
        Assert.IsEmpty(Fields(refusal, "BN"));
    }

    private static string[] PatronReplies(sip2 client, string patron, string pin, string terminalPassword = "") =>
    [
        Reply(client.PatronStatus(patron, pin, terminalPassword), "24"),
        Reply(client.PatronInformation(patron, pin, "fine", terminalPassword: terminalPassword), "64")
    ];

    private static void AssertPatronFlags(string[] responses, params string[] expected)
    {
        foreach (var response in responses)
        {
            var flags = SipLogFields.DescribeMessage(response).Fields.Single(field => field.Name == "Patron status").Children!;
            CollectionAssert.AreEquivalent(expected.Select(name => (name, "SET (Y)")).ToArray(),
                flags.Where(flag => flag.Meaning != "Not set (space)").Select(flag => (flag.Description, flag.Meaning)).ToArray(), response);
        }
    }

    private static void AssertRenewAllRefusal(sip2 client, string patron, string pin, string acknowledgement, string reason, string[] items)
    {
        var dueBefore = items.Select(item => Field(Reply(client.ItemInformation(item), "1804"), "AH")).ToArray();
        var balanceBefore = Field(Reply(client.PatronStatus(patron, pin), "24"), "BV");
        var refusal = Reply(client.RenewAll(patron, pin, acknowledgement), $"6600000{items.Length:0000}");
        Assert.AreEqual(reason, Field(refusal, "AF"));
        Assert.IsEmpty(Fields(refusal, "BM"));
        CollectionAssert.AreEqual(items.Select(item => item + " " + reason).ToArray(), Fields(refusal, "BN").Select(field => field.Value).ToArray());
        CollectionAssert.AreEqual(dueBefore, items.Select(item => Field(Reply(client.ItemInformation(item), "1804"), "AH")).ToArray());
        Assert.AreEqual(balanceBefore, Field(Reply(client.PatronStatus(patron, pin), "24"), "BV"));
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
        Reply(client.Custom($"09Y{Date}{Now.AddDays(-3).ToSipString()}APMAIN|AODEMO|AB{ItemBarcode}|"), "101YNN");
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
