using System.Globalization;
using System.Text;

namespace Clc.Sip.MockServer;

internal sealed class TerminalSession
{
    internal bool LoggedIn { get; set; }
    internal string Location { get; set; } = DemoData.MainBranch;
    internal string Vendor { get; set; } = "SIP";
    internal StringComparison PinComparison { get; set; } = StringComparison.Ordinal;
}

internal readonly record struct CommandReply(string Body, bool Accepted, string Outcome);

internal sealed class MockLibrary(SipProfile profile, char delimiter, TimeProvider clock, bool strictAuth)
{
    private const int LoanDays = 21;
    private const int LoanLimit = 6;
    private const int OverdueLimit = 3;
    private const decimal OverdueCharge = 0.50m;
    private const decimal FeeLimit = 30.00m;
    private const string Currency = "USD";
    private const string SupportedMessages = "YYYN" + "YYYYYYY" + "NNNYY";

    private readonly DemoData data = new(LocalNow(clock), clock.LocalTimeZone);
    private readonly Dictionary<(Patron Patron, Item Item, NotificationType Type, NoticeMedium Medium), NoticeDelivery> notices = [];
    private int nextFeeId = 2516100;
    private bool Polaris => profile == SipProfile.Polaris;

    internal CommandReply? Execute(SipRequest request, TerminalSession terminal)
    {
        if (request.Code == "93")
        {
            return Login(request, terminal);
        }
        if (request.Code == "99")
        {
            var date = LocalNow(clock).DateTime.ToSipString();
            var online = request.Header[4] >= '2';
            var status = online ? "YYYYNY" : "NNNNNN";
            return Response($"98{status}{(online ? "150" : "000")}003{date}2.00")
                .Add("AM", DemoData.LibraryName).Add("BX", SupportedMessages).Add("AN", terminal.Location)
                .Finish(online ? null : "SIP protocol version 2.00 or later is required.", "ACS status returned.");
        }

        lock (data)
        {
            var now = LocalNow(clock);
            var date = now.DateTime.ToSipString();
            var terminalError = !terminal.LoggedIn ? "Log in to the mock server first."
                : !DemoData.Institution.Equals(request["AO"], IdentifierComparison) ? "Unknown institution."
                : strictAuth && request["AC"] is not ("" or DemoData.TerminalPassword) ? "Incorrect terminal password." : null;
            var notice = Polaris && request.Code == "43";
            var usesPatron = notice || request.Code is "23" or "63" or "11" or "29" or "65" or "35" or "37";
            var usesItem = notice || request.Code is "17" or "11" or "29" or "09";
            var patronId = request["AA"];
            var barcode = request["AB"];
            var patron = terminalError is null && usesPatron ? FindPatron(patronId) : null;
            var item = terminalError is null && usesItem ? FindItem(request) : null;

            Patron? newPatron = null;
            Item? newItem = null;
            string? generationError = null;
            if (!strictAuth && terminalError is null && (!usesPatron || patronId != "")
                && (!usesItem || barcode != "" || request.Code == "29" && request["AJ"] != ""))
            {
                if (usesPatron && patron is null)
                {
                    patron = newPatron = data.CreatePatron(patronId, now.Date);
                    if (newPatron is null)
                    {
                        generationError = "Mock patron generation limit reached.";
                    }
                }
                if (usesItem && item is null && barcode != "" && generationError is null)
                {
                    item = newItem = data.CreateItem(barcode);
                    if (newItem is null)
                    {
                        generationError = "Mock item generation limit reached.";
                    }
                }
            }

            var error = terminalError ?? generationError;
            var patronError = error ?? (patron is null ? "Unknown patron."
                : strictAuth && !string.Equals(patron.Pin, request["AD"], terminal.PinComparison) ? "Incorrect patron PIN or password." : null);
            var reply = request.Code switch
            {
                "23" or "63" => PatronDetails(request, terminal, patron, patronError, now),
                "17" => ItemDetails(request, item, error, date),
                "11" or "29" => Lend(request, terminal, patron, item, patronError, now),
                "09" => CheckIn(request, terminal, item, error, now),
                "65" => RenewAll(request, patron, patronError, now),
                "35" => Response("36" + (patronError is null).ToY_N() + date).Add("AA", PatronId(request, patron, patronError))
                    .Finish(patronError, "Patron session ended."),
                "37" => Pay(request, patron, patronError, date),
                "43" when notice => UpdateNotice(request, patron, item, error, screenMessage: generationError is not null),
                _ => (CommandReply?)null
            };

            // Refused requests leave generation capacity and identifier allocation untouched.
            if (reply is { Accepted: true })
            {
                if (newPatron is not null)
                {
                    data.Patrons.Add(newPatron);
                }
                if (newItem is not null)
                {
                    data.Items.Add(newItem);
                }
            }
            return reply;
        }
    }

    private StringComparison IdentifierComparison => strictAuth ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;

    private bool TryResolveBranch(string code, string fallback, out string branch)
    {
        if (code == "")
        {
            branch = fallback;
            return true;
        }
        if (DemoData.Annex.Equals(code, IdentifierComparison))
        {
            branch = DemoData.Annex;
            return true;
        }
        branch = DemoData.MainBranch;
        return DemoData.MainBranch.Equals(code, IdentifierComparison);
    }

    private CommandReply Login(SipRequest request, TerminalSession terminal)
    {
        var location = request["CP"];
        var overridePin = Polaris && location is "AUTHENTICATE" or "AUTHENTICATE_INSENSITIVE";
        var validBranch = TryResolveBranch(location, DemoData.MainBranch, out var branch);
        var validCredentials = strictAuth ? request["CN"] == DemoData.User && request["CO"] == DemoData.Password
            : request["CN"] != "" && request["CO"] != "";
        var loggedIn = request.Header == "00" && validCredentials && (validBranch || overridePin);
        terminal.LoggedIn = loggedIn;
        terminal.Location = loggedIn && validBranch ? branch : DemoData.MainBranch;
        terminal.PinComparison = loggedIn && overridePin && location == "AUTHENTICATE_INSENSITIVE"
            ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var vendor = request["VP"].ToUpperInvariant();
        terminal.Vendor = loggedIn && Polaris && vendor is "3M" or "ENVISIONWARE" or "COMPRISE" or "ITG" ? vendor : "SIP";
        return new(loggedIn ? "941" : "940", loggedIn, loggedIn ? "Login accepted." : "Login refused.");
    }

    private CommandReply PatronDetails(SipRequest request, TerminalSession terminal, Patron? patron, string? error, DateTimeOffset now)
    {
        var authenticated = error is null && patron is not null;
        var info = request.Code == "63";
        var loans = authenticated ? Loans(patron!) : [];
        var overdue = loans.Where(item => IsOverdue(item, now)).ToArray();
        var recalls = loans.Where(item => item.Loan!.RecalledOn is not null).ToArray();
        var holds = authenticated ? data.Items.Where(item => item.Hold?.Patron == patron).ToArray() : [];
        var readyHolds = holds.Where(item => item.Hold!.PickupBy is not null).ToArray();
        var waitingHolds = holds.Where(item => item.Hold!.PickupBy is null).ToArray();
        var balance = authenticated ? patron!.Balance : 0;
        var eligibility = authenticated ? Eligibility(patron!, now, loans) : default;
        var registrationError = error ?? eligibility.RegistrationError;

        var flags = "              ".ToCharArray();
        flags[0] = !authenticated || eligibility.CheckoutError is not null ? 'Y' : ' ';
        flags[1] = !authenticated || eligibility.RenewalError is not null ? 'Y' : ' ';
        flags[2] = flags[3] = registrationError is not null ? 'Y' : ' ';
        flags[4] = authenticated && patron!.CardReportedLost ? 'Y' : ' ';
        flags[5] = eligibility.TooManyLoans ? 'Y' : ' ';
        flags[6] = eligibility.TooManyOverdue ? 'Y' : ' ';
        flags[11] = eligibility.ExcessiveFees ? 'Y' : ' ';
        flags[12] = recalls.Any(item => IsOverdue(item, now)) ? 'Y' : ' ';

        var header = (info ? "64" : "24") + new string(flags) + request.Header[..3] + now.DateTime.ToSipString();
        if (info)
        {
            header += authenticated
                ? Count(readyHolds.Length) + Count(overdue.Length) + Count(loans.Length) + Count(patron!.Fees.Count) + Count(recalls.Length) + Count(waitingHolds.Length)
                : new string(' ', 24);
        }
        var reply = Response(header).Add("AA", PatronId(request, patron, error)).Add("AE", authenticated ? patron!.Name : "")
            .Add("BL", (patron is not null).ToY_N()).Add("CQ", authenticated.ToY_N());
        if (!authenticated)
        {
            return reply.Finish(error, "Patron details returned.");
        }

        reply.Add("BH", Currency).Add("BV", Money(balance));
        if (Polaris)
        {
            reply.Add("FA", Money(overdue.Length * OverdueCharge)).Add("PC", patron!.Id).Add("PB", patron.Barcode);
        }
        if (info)
        {
            reply.Add("BZ", "0005").Add("CA", Count(OverdueLimit)).Add("CB", Count(LoanLimit)).Add("CC", Money(FeeLimit))
                .Add("BD", patron!.Address).Add("BE", patron.Email).Add("BF", patron.Phone);
            if (Polaris)
            {
                AddPolarisPatron(reply, patron, terminal, now.DateTime);
            }

            if (!TryRange(request, "BP", 1, out var first) || !TryRange(request, "BQ", int.MaxValue, out var last) || first > last)
            {
                return reply.Finish("Invalid patron information range.", "Patron details returned.");
            }
            if (!Polaris || request["BP"] != "" && request["BQ"] != "")
            {
                AddList(0, "AS", readyHolds.Select(item => item.Barcode));
                AddList(1, "AT", overdue.Select(item => item.Barcode));
                AddList(2, "AU", loans.Select(item => item.Barcode));
                AddList(3, "AV", patron.Fees.Select(fee => FineEntry(fee, terminal.Vendor)));
                AddList(4, "BU", recalls.Select(item => item.Barcode));
                AddList(5, "CD", waitingHolds.Select(item => item.Barcode));

                void AddList(int index, string id, IEnumerable<string> entries)
                {
                    if (request.Header[21 + index] == 'Y')
                    {
                        foreach (var entry in entries.Skip(first - 1).Take(last - first + 1))
                        {
                            reply.Add(id, entry);
                        }
                    }
                }
            }
        }
        if (overdue.Length > 0)
        {
            reply.Add("AF", "This account has overdue items.");
        }
        return reply.Finish(registrationError, "Patron details returned.");
    }

    private static void AddPolarisPatron(Reply reply, Patron patron, TerminalSession terminal, DateTime now)
    {
        reply.Add("BC", patron.BirthDate.ToSipString()).Add("PX", patron.Expires.ToSipString()).Add("PY", (patron.Expires < now).ToY_N())
            .Add("PA", "1").Add("PE", patron.Branch).Add("PS", patron.Branch == DemoData.MainBranch ? "Eastbank" : "Willow district")
            .Add("PZ", "00000").Add("U1", "Friends of Fernwater").Add("U2", "Adult services")
            .Add("U3", "English").Add("U4", "YES Computer Access").Add("U5", "Email reminders");
        if (terminal.Vendor == "ENVISIONWARE")
        {
            reply.Add("DB", Money(patron.Credit)).Add("SI", patron.Id);
        }
    }

    private string FineEntry(Fee fee, string vendor)
    {
        var amount = Money(fee.Balance);
        if (!Polaris)
        {
            return $"{fee.Description} ${amount}";
        }
        if (vendor == "3M")
        {
            var text = $"{amount} {fee.Description}";
            return fee.Item is null ? text : $"{text} {fee.Item.Title}";
        }
        var entry = $"{fee.Id} ${amount}";
        if (vendor is "COMPRISE" or "ENVISIONWARE" or "ITG")
        {
            entry += $" \"Charge {fee.Description}\"";
            if (fee.Item is not null)
            {
                entry += $" {fee.Item.Barcode} {fee.Item.Title}";
            }
        }
        return entry;
    }

    private CommandReply ItemDetails(SipRequest request, Item? item, string? error, string date)
    {
        var status = item switch
        {
            null => "01", { Missing: true } => "13", { Loan.RecalledOn: not null } => "07", { Loan: not null } => "04",
            { InTransit: true } => "10", { Hold: not null } => "08", _ => "03"
        };
        var feeType = item?.RentalFee > 0 ? FeeType.Rental : FeeType.Other;
        var reply = new Reply($"18{status}{(item is null ? "01" : "02")}{feeType}{date}", delimiter)
            .Add("AB", request["AB"]).Add("AJ", item?.Title ?? "");
        if (item is not null)
        {
            var zone = clock.LocalTimeZone;
            reply.Add("CF", item.Hold is null ? "0" : "1").Add("AH", item.Loan?.Due.ToSipString(zone))
                .Add("CJ", item.Loan?.RecalledOn?.ToSipString(zone)).Add("CM", item.Hold?.PickupBy?.ToSipString(zone))
                .Add("BG", DemoData.LibraryName).Add("CK", item.Media).Add("AQ", item.Branch).Add("AP", item.Location).Add("CH", item.Properties);
            if (item.RentalFee > 0)
            {
                reply.Add("BH", Currency).Add("BV", Money(item.RentalFee));
            }
        }
        return reply.Finish(error ?? (item is null ? "Unknown item." : null), "Item details returned.");
    }

    private CommandReply Lend(SipRequest request, TerminalSession terminal, Patron? patron, Item? item, string? error, DateTimeOffset now)
    {
        var checkout = request.Code == "11";
        var noBlock = request.Header[1] == 'Y';
        var effectiveDate = noBlock ? request.TransactionDate : now;
        var sameBorrower = item?.Loan is not null && item.Loan.Patron == patron && error is null;
        var renew = !checkout || sameBorrower;
        var actions = (checkout ? CirculationAction.Checkout : CirculationAction.None)
            | (renew ? CirculationAction.Renew : CirculationAction.None);
        if (error is null && noBlock)
        {
            error = RegistrationError(patron!, now.DateTime);
        }
        else if (error is null)
        {
            var eligibility = Eligibility(patron!, now, Loans(patron!));
            error = renew ? eligibility.RenewalError : eligibility.CheckoutError;
        }
        error ??= request["BI"] == "Y" ? "Cancellation is unsupported. No circulation change was made."
            : request["BI"] is not ("" or "N") || !ValidAcknowledgement(request) ? "Invalid circulation flag."
            : effectiveDate > now.AddMinutes(5) ? "Transaction date is in the future."
            : item is null ? "Unknown item." : null;

        if (error is null && item is not null)
        {
            error = noBlock ? OfflineCirculationError(item, effectiveDate, actions) : null;
            error ??= renew
                ? checkout && request.Header[0] == 'N' ? "Terminal renewals are disabled." : RenewalError(item, patron!, request, noBlock)
                : CheckoutError(item, patron!, request, noBlock);
        }

        if (error is null && item is not null)
        {
            if (renew)
            {
                error = RenewLoan(item, request, now, effectiveDate, actions);
            }
            else
            {
                var due = request.OptionalDate ?? AddCalendarDays(effectiveDate, LoanDays);
                error = DueDateError(due, effectiveDate, now, null);
                if (error is null)
                {
                    item.Loan = new(patron!, effectiveDate, due);
                    item.Hold = null;
                    item.Location = terminal.Location;
                    SetProperties(item, request);
                    ChargeRental(item, patron!);
                    item.RecordCirculation(effectiveDate, actions);
                }
            }
        }

        var ok = error is null;
        var reply = Response($"{(checkout ? "12" : "30")}{(ok ? '1' : '0')}{sameBorrower.ToY_N()}{Magnetic(item)}{ok.ToY_N()}{now.DateTime.ToSipString()}")
            .Add("AA", PatronId(request, patron, ok || sameBorrower ? null : error)).Add("AB", item?.Barcode ?? request["AB"])
            .Add("AJ", item?.Title ?? "").Add("AH", ok ? item!.Loan!.Due.ToSipString(clock.LocalTimeZone) : "")
            .Add("CK", item?.Media).Add("CH", item?.Properties);
        if (item?.RentalFee > 0)
        {
            reply.Add("BT", FeeType.Rental).Add("BH", Currency).Add("BV", Money(item.RentalFee));
        }
        return reply.Finish(error, renew ? "Loan renewed." : "Item checked out.");
    }

    private CommandReply CheckIn(SipRequest request, TerminalSession terminal, Item? item, string? error, DateTimeOffset now)
    {
        var noBlock = request.Header[0] == 'Y';
        var effectiveDate = noBlock ? request.TransactionDate : now;
        var validBranch = TryResolveBranch(request["AP"], terminal.Location, out var location);
        var action = DemoData.CheckInAction(location);
        var returned = request.OptionalDate!.Value;
        var loan = item?.Loan;
        error ??= request["BI"] == "Y" ? "Cancellation is unsupported. No circulation change was made."
            : request["BI"] is not ("" or "N") ? "Invalid cancellation flag."
            : !validBranch ? "Unknown return location."
            : item is null ? "Unknown item." : item.Missing ? "Item is marked missing."
            : effectiveDate > now.AddMinutes(5) ? "Transaction date is in the future."
            : noBlock ? OfflineCirculationError(item, effectiveDate,
                item.InTransit && location == item.Destination ? action : CirculationAction.CheckIn) : null;
        error ??= returned > now.AddMinutes(5) || noBlock && returned > effectiveDate || loan is not null && returned < loan.Borrowed
            ? "Return date is outside the loan period."
            : item is { Loan: null, InTransit: false } && !noBlock ? "Item is already in the library." : null;

        var alertCode = "  ";
        var outcome = "Item checked in.";
        string? receipt = null;
        if (error is null && item is not null)
        {
            item.Loan = null;
            item.Location = location;
            SetProperties(item, request);
            if (item.Hold is Hold hold)
            {
                var localHold = hold.Pickup == location;
                alertCode = localHold ? "02" : "01";
                item.Hold = hold with { PickupBy = localHold ? AddCalendarDays(returned, 5) : null };
                outcome = localHold ? "Item checked in to the hold shelf." : "Item checked in for transfer to the hold pickup branch.";
            }
            else if (item.InTransit)
            {
                alertCode = "04";
                outcome = "Item checked in for transfer to its home branch.";
            }
            if (loan is not null && returned > loan.Due)
            {
                AddFee(loan.Patron, item, FeeType.Overdue, "Overdue charge", OverdueCharge);
                receipt = $"An overdue charge of ${Money(OverdueCharge)} was added.";
            }
            item.RecordCirculation(effectiveDate, action);
        }

        var ok = error is null;
        var reply = Response($"10{(ok ? "1Y" : "0N")}{Magnetic(item)}{(alertCode != "  ").ToY_N()}{now.DateTime.ToSipString()}")
            .Add("AB", request["AB"]).Add("AQ", item?.Branch ?? "").Add("AJ", item?.Title).Add("AA", ok ? loan?.Patron.Barcode : null)
            .Add("CK", item?.Media).Add("CH", item?.Properties).Add("AG", receipt);
        if (ok && item is not null)
        {
            reply.Add("CL", alertCode == "02" ? "2" : item.InTransit ? "3" : "1");
            if (Polaris)
            {
                reply.Add("CV", alertCode).Add("CR", item.Collection).Add("CS", item.CallNumber)
                    .Add("CT", item.Hold?.Pickup).Add("CY", item.Hold?.Patron.Barcode).Add("DA", item.Hold?.Patron.Name);
            }
        }
        return reply.Finish(error, outcome);
    }

    private CommandReply RenewAll(SipRequest request, Patron? patron, string? error, DateTimeOffset now)
    {
        var renewed = new List<string>();
        var unrenewed = new List<string>();
        if (error is null)
        {
            var loans = Loans(patron!);
            error = Eligibility(patron!, now, loans).RenewalError
                ?? (ValidAcknowledgement(request) ? null : "Invalid fee acknowledgement flag.");
            foreach (var item in loans)
            {
                var reason = error ?? RenewalError(item, patron!, request, false)
                    ?? RenewLoan(item, request, now, now, CirculationAction.Renew);
                if (reason is null)
                {
                    renewed.Add(item.Barcode);
                }
                else
                {
                    unrenewed.Add(item.Barcode + " " + reason);
                }
            }
            if (error is null && renewed.Count == 0)
            {
                error = unrenewed.Count > 0 ? "No items eligible for renewal." : "No items checked out.";
            }
        }
        var reply = Response($"66{(error is null ? '1' : '0')}{Count(renewed.Count)}{Count(unrenewed.Count)}{now.DateTime.ToSipString()}");
        foreach (var barcode in renewed)
        {
            reply.Add("BM", barcode);
        }
        foreach (var reason in unrenewed)
        {
            reply.Add("BN", reason);
        }
        return reply.Finish(error, $"Renewed {renewed.Count} (unrenewed {unrenewed.Count}).");
    }

    private CommandReply Pay(SipRequest request, Patron? patron, string? error, string date)
    {
        var reference = request["BK"];
        var outcome = "Payment applied.";
        if (error is null && patron is not null)
        {
            var type = request.Header[18..20];
            var method = request.Header[20..22];
            if (request.Header[22..] != Currency || type is not ['0', >= '1' and <= '9'] || method is not ("00" or "01" or "02") ||
                !sip2.TryParseFeeAmount(request["BV"], ".", out var amount) || amount <= 0 || decimal.Round(amount, 2) != amount)
            {
                error = "Use a positive USD amount in cents and a supported fee and payment type.";
            }
            else
            {
                var payment = new Payment(type, method, request["CG"], amount);
                if (reference != "" && patron.Payments.TryGetValue(reference, out var previous))
                {
                    error = previous == payment ? null : "Transaction ID already used for a different payment.";
                    outcome = "Payment already applied.";
                }
                else
                {
                    error = ApplyPayment(patron, payment, reference);
                }
            }
        }
        return Response("38" + (error is null).ToY_N() + date).Add("AA", PatronId(request, patron, error))
            .Add("BK", reference == "" ? null : reference).Finish(error, outcome);
    }

    private static string? ApplyPayment(Patron patron, Payment payment, string reference)
    {
        var matching = patron.Fees.Where(fee => (payment.FeeId == "" || fee.Id == payment.FeeId) &&
            (payment.Type == FeeType.Other || fee.Type == payment.Type)).ToArray();
        if (matching.Length == 0)
        {
            return "No matching outstanding fees.";
        }
        if (payment.Amount > matching.Sum(fee => fee.Balance))
        {
            return "Payment exceeds the matching outstanding balance.";
        }
        if (reference != "" && patron.Payments.Count >= 1024)
        {
            return "Mock payment reference limit reached.";
        }
        var remaining = payment.Amount;
        foreach (var fee in matching)
        {
            var applied = Math.Min(fee.Balance, remaining);
            if (applied == fee.Balance)
            {
                patron.Fees.Remove(fee);
            }
            else
            {
                patron.Fees[patron.Fees.IndexOf(fee)] = fee with { Balance = fee.Balance - applied };
            }
            remaining -= applied;
            if (remaining == 0)
            {
                break;
            }
        }
        if (reference != "")
        {
            patron.Payments.Add(reference, payment);
        }
        return null;
    }

    private CommandReply UpdateNotice(SipRequest request, Patron? patron, Item? item, string? error, bool screenMessage)
    {
        var status = (NoticeStatus)int.Parse(request.Header.AsSpan(0, 2), CultureInfo.InvariantCulture);
        var medium = (NoticeMedium)int.Parse(request.Header.AsSpan(38, 3), CultureInfo.InvariantCulture);
        var type = (NotificationType)int.Parse(request.Header.AsSpan(41, 3), CultureInfo.InvariantCulture);
        var delivery = request.OptionalDate!.Value;
        error ??= patron is null ? "Unknown patron." : item is null ? "Unknown item."
            : !Enum.IsDefined(status) || !Enum.IsDefined(medium) || !Enum.IsDefined(type) ? "Invalid notice delivery code." : null;
        if (error is null)
        {
            var key = (patron!, item!, type, medium);
            if (notices.TryGetValue(key, out var previous) && previous.Date > delivery)
            {
                error = "A newer notice delivery update is already on file.";
            }
            else
            {
                notices[key] = new(delivery, status, request["DE"]);
            }
        }
        return Response("44" + (error is null).ToY_N()).Add("AA", request["AA"])
            .Add("BK", request.Has("BK") ? request["BK"] : null).Add("AB", request["AB"])
            .Finish(error, "Notice delivery updated.", screenMessage);
    }

    private Patron? FindPatron(string id) => data.Patrons.FirstOrDefault(patron => patron.Barcode == id ||
        Polaris && string.Equals(patron.Username, id, StringComparison.OrdinalIgnoreCase));

    private Item? FindItem(SipRequest request)
    {
        var barcode = request["AB"];
        if (request.Code == "29" && barcode == "" && request["AJ"] is { Length: > 0 } title)
        {
            return data.Items.FirstOrDefault(item => string.Equals(item.Title, title, StringComparison.OrdinalIgnoreCase));
        }
        return data.Items.FirstOrDefault(item => item.Barcode == barcode);
    }

    private Item[] Loans(Patron patron) => data.Items.Where(item => item.Loan?.Patron == patron).ToArray();

    private static string? RegistrationError(Patron patron, DateTime now) => patron.CardReportedLost ? "Patron card has been reported lost."
        : patron.Blocked ? "Patron circulation privileges are blocked."
        : patron.Expires < now ? "Patron registration has expired." : null;

    private static AccountEligibility Eligibility(Patron patron, DateTimeOffset now, Item[] loans) =>
        new(RegistrationError(patron, now.DateTime), loans.Length >= LoanLimit,
            loans.Count(item => IsOverdue(item, now)) >= OverdueLimit, patron.Balance >= FeeLimit);

    private static bool IsOverdue(Item item, DateTimeOffset now) => item.Loan!.Due < now;

    private static string? CheckoutError(Item item, Patron patron, SipRequest request, bool noBlock) => item.Missing ? "Item is marked missing."
        : item.Loan is not null ? "Item is already checked out."
        : item.InTransit || item.Hold is Hold hold && hold.Patron != patron ? "Item is unavailable for checkout."
        : RentalError(item, request, noBlock);

    private static string? RenewalError(Item item, Patron patron, SipRequest request, bool noBlock) => item.Loan?.Patron != patron
        ? "Item is not checked out to this patron." : !item.Renewable || item.Loan.Renewed || item.Loan.RecalledOn is not null
        ? "Item is not eligible for another renewal." : item.Hold is not null ? "Another patron is waiting for this item."
        : RentalError(item, request, noBlock);

    private static string? RentalError(Item item, SipRequest request, bool noBlock) => item.RentalFee > 0 && !noBlock && request["BO"] != "Y"
        ? "Acknowledge the rental fee before proceeding." : null;

    private string? RenewLoan(Item item, SipRequest request, DateTimeOffset now, DateTimeOffset effectiveDate, CirculationAction actions)
    {
        var loan = item.Loan!;
        var due = request.OptionalDate ?? AddCalendarDays(loan.Due > effectiveDate ? loan.Due : effectiveDate, LoanDays);
        var error = DueDateError(due, effectiveDate, now, loan.Due);
        if (error is not null)
        {
            return error;
        }

        item.Loan = loan with { Due = due, Renewed = true };
        SetProperties(item, request);
        ChargeRental(item, loan.Patron);
        item.RecordCirculation(effectiveDate, actions);
        return null;
    }

    // shortcut: repeated offline actions in one second are ambiguous, use transaction IDs if finer ordering is needed.
    private static string? OfflineCirculationError(Item item, DateTimeOffset date, CirculationAction conflicts) => date < item.LastCirculationDate
        ? "Offline transaction is older than the item's latest circulation event."
        : date == item.LastCirculationDate && (item.ActionsAtLastDate & conflicts) != 0
            ? "Offline transaction conflicts with a circulation event in the same second." : null;

    private void ChargeRental(Item item, Patron patron)
    {
        if (item.RentalFee > 0)
        {
            AddFee(patron, item, FeeType.Rental, "Rental charge", item.RentalFee);
        }
    }

    private void AddFee(Patron patron, Item item, string type, string description, decimal amount)
    {
        var existing = patron.Fees.FindIndex(fee => fee.Item == item && fee.Type == type);
        if (existing < 0)
        {
            patron.Fees.Add(new((nextFeeId++).ToString(CultureInfo.InvariantCulture), type, description, item, amount));
        }
        else
        {
            var fee = patron.Fees[existing];
            patron.Fees[existing] = fee with { Balance = fee.Balance + amount };
        }
    }

    private static void SetProperties(Item item, SipRequest request)
    {
        if (request.Has("CH"))
        {
            item.Properties = request["CH"];
        }
    }

    private DateTimeOffset AddCalendarDays(DateTimeOffset instant, int days)
    {
        var zone = clock.LocalTimeZone;
        return SipWire.CalendarInstant(TimeZoneInfo.ConvertTime(instant, zone).DateTime.AddDays(days), zone);
    }

    private string? DueDateError(DateTimeOffset due, DateTimeOffset effectiveDate, DateTimeOffset now, DateTimeOffset? previousDue) =>
        due <= effectiveDate || due <= previousDue || due > SipWire.CalendarInstant(now.DateTime.AddYears(1), clock.LocalTimeZone)
            ? "The due date must advance the loan and fall within the next year." : null;

    private static string PatronId(SipRequest request, Patron? patron, string? error) => error is null ? patron?.Barcode ?? request["AA"] : request["AA"];
    private static string Magnetic(Item? item) => item?.Magnetic.ToY_N() ?? "U";
    private static bool ValidAcknowledgement(SipRequest request) => request["BO"] is "" or "N" or "Y";
    private static string Money(decimal amount) => amount.ToString("0.00", CultureInfo.InvariantCulture);
    private static string Count(int count) => count.ToString("0000", CultureInfo.InvariantCulture);

    private static DateTimeOffset LocalNow(TimeProvider clock)
    {
        var date = clock.GetLocalNow();
        return date.AddTicks(-(date.Ticks % TimeSpan.TicksPerSecond));
    }

    private static bool TryRange(SipRequest request, string field, int defaultValue, out int value)
    {
        value = defaultValue;
        return request[field] == "" || int.TryParse(request[field], NumberStyles.None, CultureInfo.InvariantCulture, out value) && value > 0;
    }

    private Reply Response(string header) => new Reply(header, delimiter).Add("AO", DemoData.Institution);

    private readonly record struct AccountEligibility(string? RegistrationError, bool TooManyLoans, bool TooManyOverdue, bool ExcessiveFees)
    {
        internal string? RenewalError => RegistrationError ?? (ExcessiveFees ? "Outstanding fees exceed the circulation limit."
            : TooManyOverdue ? "Too many overdue items." : null);
        internal string? CheckoutError => RenewalError ?? (TooManyLoans ? "Checkout limit reached." : null);
    }

    private sealed record NoticeDelivery(DateTimeOffset Date, NoticeStatus Status, string Comment);

    private sealed class Reply(string header, char delimiter)
    {
        private readonly StringBuilder message = new(header);

        internal Reply Add(string id, string? value)
        {
            if (value is not null)
            {
                message.Append(id).Append(value).Append(delimiter);
            }
            return this;
        }

        internal CommandReply Finish(string? error, string success, bool screenMessage = true)
        {
            var outcome = error ?? success;
            if (screenMessage)
            {
                Add("AF", outcome);
            }
            return new(message.ToString(), error is null, outcome);
        }
    }
}
