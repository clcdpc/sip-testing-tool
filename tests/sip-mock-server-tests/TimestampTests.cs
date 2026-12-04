using System.Globalization;
using static Clc.Sip.MockServer.Tests.Fixture;

namespace Clc.Sip.MockServer.Tests;

[TestClass]
public sealed class TimestampTests
{
    private const string Borrower = "10000000000002";
    private const string FallEarly = "20261101   Z055000";
    private const string FallLate = "20261101   Z061000";
    private const string FallNow = "20261101   Z062000";
    private static readonly TimeZoneInfo Eastern = TimeZoneInfo.CreateCustomTimeZone("Test Eastern", TimeSpan.FromHours(-5),
        "Test Eastern", "Test Standard", "Test Daylight",
        [TimeZoneInfo.AdjustmentRule.CreateAdjustmentRule(new(2020, 1, 1), new(2030, 12, 31), TimeSpan.FromHours(1),
            TimeZoneInfo.TransitionTime.CreateFloatingDateRule(new(1, 1, 1, 2, 0, 0), 3, 2, DayOfWeek.Sunday),
            TimeZoneInfo.TransitionTime.CreateFloatingDateRule(new(1, 1, 1, 2, 0, 0), 11, 1, DayOfWeek.Sunday))]);

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task EarlierOfflineCheckinCannotUndoAHoldShelfReceiptDuringFallBack(bool offlineReceipt)
    {
        await using var server = Start(clock: new TestClock(Eastern) { Current = new(2026, 11, 1, 6, 20, 0) });
        using var client = Connect(server, SipProfile.Polaris);
        Reply(client.Custom(Login), "941");
        const string item = "20000000000007";
        const string transfer = "20261101   Z054000";
        Assert.AreEqual("01", Field(Reply(client.Custom(CheckIn(item, transfer, transfer, "WILLOW", "In transit")), "101"), "CV"));
        Assert.AreEqual("02", Field(Reply(client.Custom(CheckIn(item, FallLate, FallLate, "MAIN", "On shelf", offlineReceipt)), "101"), "CV"));
        var delayed = Reply(client.Custom(CheckIn(item, FallEarly, FallEarly, "WILLOW", "Delayed transfer")), "100");
        StringAssert.Contains(Field(delayed, "AF"), "older than");

        var shelf = Reply(client.Custom(ItemInfo(item, FallNow)), "1808");
        Assert.AreEqual("MAIN", Field(shelf, "AP"));
        Assert.AreEqual("On shelf", Field(shelf, "CH"));
        Assert.AreEqual("20261106    011000", Field(shelf, "CM"));
    }

    [TestMethod]
    public async Task EarlierNoticeCannotReplaceALaterDeliveryDuringFallBack()
    {
        await using var server = Start(clock: new TestClock(Eastern) { Current = new(2026, 11, 1, 6, 20, 0) });
        using var client = Connect(server, SipProfile.Polaris);
        Reply(client.Custom(Login), "941");
        string Notice(string delivery) => $"4301{FallNow}{delivery}004003AODEMO|AA{PatronBarcode}|AB{ItemBarcode}|";

        Reply(client.Custom(Notice(FallLate)), "44Y");
        Reply(client.Custom(Notice(FallEarly)), "44N");
        Reply(client.Custom(Notice("20261101   R011000")), "44Y");
    }

    [TestMethod]
    public async Task RepeatedLocalSecondDistinguishesInstantsAndMatchesEquivalentOffsets()
    {
        await using var server = Start(clock: new TestClock(Eastern) { Current = new(2026, 11, 1, 6, 20, 0) });
        using var client = Connect(server);
        Reply(client.Custom(Login), "941");
        const string first = "20261101   Z051000";
        const string firstWithOffset = "20261101   Q011000";
        var checkout = Reply(client.Custom(Lend("11", first)), "121NNY20261101    012000");
        Assert.AreEqual("20261122    011000", Field(checkout, "AH"));
        StringAssert.Contains(Field(Reply(client.Custom(Lend("11", firstWithOffset)), "120"), "AF"), "same second");
        Reply(client.Custom(CheckIn(ItemBarcode, first, firstWithOffset, "MAIN", "First return")), "101");
        Reply(client.Custom(Lend("11", FallLate)), "121");

        foreach (var sameInstant in new[] { "20261101   R011000", "20261101    011000" })
        {
            StringAssert.Contains(Field(Reply(client.Custom(Lend("11", sameInstant)), "120"), "AF"), "same second");
        }
        StringAssert.Contains(Field(Reply(client.Custom(Lend("11", FallEarly)), "120"), "AF"), "older than");
        StringAssert.Contains(Field(Reply(client.Custom(Lend("29", FallEarly)), "300"), "AF"), "older than");
        var beforeLoan = Reply(client.Custom(CheckIn(ItemBarcode, FallNow, FallEarly, "MAIN", "Earlier return")), "100");
        StringAssert.Contains(Field(beforeLoan, "AF"), "outside the loan period");
        Reply(client.Custom(Lend("29", FallNow)), "301");
    }

    [TestMethod]
    public async Task RenewAllUsesTheLaterProcessingInstantDuringFallBack()
    {
        await using var server = Start(clock: new TestClock(Eastern) { Current = new(2026, 11, 1, 6, 10, 0) });
        using var client = Connect(server);
        Reply(client.Custom(Login), "941");
        const string renewed = "20000000000009";
        var renew = Reply(client.Custom($"65{FallLate}AODEMO|AA10000000000006|ADJuniper6|"), "6610001000220261101    011000");
        Assert.AreEqual(renewed, Field(renew, "BM"));
        var delayed = Reply(client.Custom(CheckIn(renewed, FallEarly, FallEarly, "WILLOW", "Delayed checkin")), "100");
        StringAssert.Contains(Field(delayed, "AF"), "older than");
    }

    [TestMethod]
    [DataRow(3, 8, 6, "20260308   Z070300", "20260308   Z070301")]
    [DataRow(11, 1, 5, "20261101   Z060300", "20261101   Z060301")]
    public async Task TransactionAndReturnClockSkewUseFiveElapsedMinutes(int month, int day, int hour, string limit, string afterLimit)
    {
        var clock = new TestClock(Eastern) { Current = new(2026, month, day, hour, 58, 0) };
        await using var server = Start(clock: clock);
        using var client = Connect(server);
        Reply(client.Custom(Login), "941");
        StringAssert.Contains(Field(Reply(client.Custom(Lend("11", afterLimit)), "120"), "AF"), "in the future");
        Reply(client.Custom(Lend("11", limit)), "121");
        var futureScan = Reply(client.Custom(CheckIn(ItemBarcode, afterLimit, limit, "MAIN", "Future scan")), "100");
        StringAssert.Contains(Field(futureScan, "AF"), "in the future");
        var futureReturn = Reply(client.Custom(CheckIn(ItemBarcode, limit, afterLimit, "MAIN", "Future return")), "100");
        StringAssert.Contains(Field(futureReturn, "AF"), "outside the loan period");
        Reply(client.Custom(CheckIn(ItemBarcode, limit, limit, "MAIN", "Returned", offline: false)), "101");
    }

    [TestMethod]
    [DataRow(false, 5, "20261101   Q011000")]
    [DataRow(false, 6, "20261101   R011000")]
    [DataRow(true, 5, "20261101   Q011000")]
    [DataRow(true, 6, "20261101   R011000")]
    public async Task DueDatesAndOverdueStatusFollowAbsoluteOrderDuringFallBack(bool renewal, int utcHour, string dueInRequest)
    {
        var due = new DateTime(2026, 11, 1, utcHour, 10, 0);
        var clock = new TestClock(Eastern) { Current = due.AddMinutes(-15) };
        await using var server = Start(clock: clock);
        using var client = Connect(server);
        Reply(client.Custom(Login), "941");
        if (renewal)
        {
            Reply(client.Custom(Lend("11", Utc(due.AddMinutes(-30)), Utc(due.AddMinutes(-25)))), "121");
        }
        var loan = Reply(client.Custom(Lend(renewal ? "29" : "11", Utc(due.AddMinutes(-20)), dueInRequest)), renewal ? "301" : "121");
        Assert.AreEqual(Utc(due), Field(loan, "AH"));
        var item = Reply(client.Custom(ItemInfo(ItemBarcode, Utc(clock.Current))), "1804");
        Assert.AreEqual(Utc(due), Field(item, "AH"));

        var before = Reply(client.Custom(PatronInfo(Utc(clock.Current), " Y    ")), "64");
        Assert.IsEmpty(Fields(before, "AT"));
        clock.Current = due.AddMinutes(1);
        var afterDue = Utc(clock.Current);
        Assert.AreEqual(ItemBarcode, Field(Reply(client.Custom(PatronInfo(afterDue, " Y    ")), "64"), "AT"));
        var returned = Reply(client.Custom(CheckIn(ItemBarcode, afterDue, afterDue, "MAIN", "Overdue return")), "101");
        StringAssert.Contains(Field(returned, "AG"), "$0.50");

        static string Utc(DateTime date) => date.ToString("yyyyMMdd   'Z'HHmmss", CultureInfo.InvariantCulture);
    }

    [TestMethod]
    public async Task SpringGapRejectsUnzonedRequestsAndMovesGeneratedDueDatesForward()
    {
        await using var server = Start(clock: new TestClock(Eastern) { Current = new(2026, 2, 15, 7, 10, 0) });
        using var wire = new WireClient(server.Ports[SipProfile.Standard]);
        const string present = "20260215    021000";
        const string gap = "20260308    021000";
        await wire.WriteAsync(Login + "\r" + Lend("11", gap) + "\r" + Lend("11", present, gap) + "\r" +
            Lend("11", present) + "\r" + Lend("11", present, "20260308   R021000", "20000000000011") + "\r");
        Assert.AreEqual("941", await wire.ReadAsync());
        Assert.AreEqual("96", await wire.ReadAsync());
        Assert.AreEqual("96", await wire.ReadAsync());
        var generated = await wire.ReadAsync();
        StringAssert.StartsWith(generated, "121NNY" + present);
        var explicitDue = await wire.ReadAsync();
        StringAssert.StartsWith(explicitDue, "121NNY" + present);
        Assert.AreEqual("20260308    031000", Field(generated!, "AH"));
        Assert.AreEqual(Field(generated!, "AH"), Field(explicitDue!, "AH"));
    }

    [TestMethod]
    public async Task HoldPickupDatesMoveForwardThroughTheSpringGap()
    {
        var clock = new TestClock(Eastern) { Current = new(2026, 3, 3, 7, 10, 0) };
        await using var server = Start(clock: clock);
        using var client = Connect(server, SipProfile.Polaris);
        Reply(client.Custom(Login), "941");
        const string returned = "20260303   Z071000";
        const string expectedPickup = "20260308    031000";
        var seededHold = Reply(client.Custom(ItemInfo("20000000000004", returned)), "1808");
        Assert.AreEqual(expectedPickup, Field(seededHold, "CM"));

        clock.Current = clock.Current.AddDays(1);
        const string scanned = "20260304   Z071000";
        const string item = "20000000000007";
        Reply(client.Custom(CheckIn(item, scanned, returned, "MAIN", "On shelf")), "101");
        var receivedHold = Reply(client.Custom(ItemInfo(item, scanned)), "1808");
        Assert.AreEqual(expectedPickup, Field(receivedHold, "CM"));
    }

    [TestMethod]
    public async Task SeededRecallDateMovesForwardThroughTheSpringGap()
    {
        await using var server = Start(clock: new TestClock(Eastern) { Current = new(2026, 3, 14, 6, 10, 0) });
        using var client = Connect(server);
        Reply(client.Custom(Login), "941");
        var recalled = Reply(client.Custom(ItemInfo("20000000000010", "20260314   Z061000")), "1807");
        Assert.AreEqual("20260308    031000", Field(recalled, "CJ"));
    }

    [TestMethod]
    public async Task RegistrationAndSeedDatesFollowTheLocalCalendar()
    {
        var clock = new TestClock(Eastern) { Current = new(2026, 11, 1, 3, 50, 0) };
        await using var server = Start(clock: clock);
        using var client = Connect(server, SipProfile.Polaris);
        Reply(client.Custom(Login), "941");
        var seed = Reply(client.Custom(ItemInfo("20000000000002", "20261101   Z035000")), "1804");
        Assert.AreEqual("20261107    235000", Field(seed, "AH"));

        clock.Current = new(2027, 11, 1, 3, 59, 59);
        var expiresToday = Reply(client.Custom(PatronInfo("20271101   Z035959")), "64              00020271031    235959");
        Assert.AreEqual("20271031    235959", Field(expiresToday, "PX"));
        Assert.AreEqual("N", Field(expiresToday, "PY"));
        clock.Current = clock.Current.AddSeconds(1);
        var expired = Reply(client.Custom(PatronInfo("20271101   Z040000")), "64YYYY          00020271101    000000");
        Assert.AreEqual(Field(expiresToday, "PX"), Field(expired, "PX"));
        Assert.AreEqual("Y", Field(expired, "PY"));
    }

    private static string Lend(string code, string scanned, string? due = null, string item = ItemBarcode) =>
        $"{code}YY{scanned}{due ?? new string(' ', 18)}AODEMO|AA{Borrower}|AB{item}|AD2345|";

    private static string CheckIn(string item, string scanned, string returned, string branch, string properties, bool offline = true) =>
        $"09{(offline ? 'Y' : 'N')}{scanned}{returned}AODEMO|AB{item}|AP{branch}|CH{properties}|";

    private static string ItemInfo(string item, string date) => $"17{date}AODEMO|AB{item}|";

    private static string PatronInfo(string date, string summary = "      ") => $"63000{date}{summary}    AODEMO|AA{Borrower}|AD2345|";
}
