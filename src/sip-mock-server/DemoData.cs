using System.Globalization;

namespace Clc.Sip.MockServer;

internal sealed class DemoData
{
    internal const string Institution = "DEMO";
    internal const string LibraryName = "Fernwater Library";
    internal const string MainBranch = "MAIN";
    internal const string Annex = "WILLOW";
    internal const string User = "demo";
    internal const string Password = "demo";
    internal const string TerminalPassword = "desk";
    internal const string PrimaryPatron = "10000000000001";
    internal const string PrimaryPin = "1234";
    internal const string FirstItem = "20000000000001";
    internal const int GeneratedRecordLimit = 1024;

    private static readonly string[] FirstNames = ["Robin", "Tessa", "Sam", "Morgan"];
    private static readonly string[] LastNames = ["Wrenmere", "Alderbrook", "Finchwell", "Brookfern"];
    private static readonly (string Title, string Author, string Cutter)[] BookSeries =
    [
        ("The Fernwater Atlas", "Lena Alderfen", "ALD"),
        ("Letters from Alder Quay", "Ivo Sedgewell", "SED"),
        ("The Willow Field Guide", "Mara Reedgrove", "REE")
    ];

    internal List<Patron> Patrons { get; }
    internal List<Item> Items { get; }
    private readonly int seededPatronCount;
    private readonly int seededItemCount;

    internal DemoData(DateTimeOffset now, TimeZoneInfo zone)
    {
        var localNow = now.DateTime;
        DateTimeOffset CalendarDate(int days) => SipWire.CalendarInstant(localNow.AddDays(days), zone);
        var registered = now.Date.AddYears(-2);
        var nora = new Patron(1, "Nora Vélin", "nvelin", PrimaryPin, new(1987, 4, 18), "18 Lantern Walk", registered);
        var eli = new Patron(2, "Eli Ternwell", "eternwell", "2345", new(1993, 11, 2), "7 Inkwell Lane", registered);
        var ines = new Patron(3, "Inés Alderwick", "ialderwick", "3456", new(1978, 8, 22), "42 Raincap Way", now.Date.AddYears(-4)) { Branch = Annex };
        var rowan = new Patron(4, "Rowan Fenlow", "rfenlow", "4567", new(1982, 1, 25), "11 Paperbark Close", registered) { Blocked = true };
        var mira = new Patron(5, "Mira Thistledown", "mthistledown", "5678", new(1999, 5, 14), "9 Willowglass Court", registered) { Credit = 7.25m, Branch = Annex };
        var devon = new Patron(6, "Devon Brambletide", "dbrambletide", "Juniper6", new(1991, 3, 8), "27 Juniper Mews", registered) { Branch = Annex };
        var avery = new Patron(7, "Avery Sedgewick", "asedgewick", "6789", new(1996, 9, 12), "6 Cattail Lane", registered) { CardReportedLost = true };
        var robin = new Patron(8, "Robin Ashgrove", "rashgrove", "8901", new(1995, 4, 9), "25 Bluebell Lane", registered);
        Patrons = [nora, eli, ines, rowan, mira, devon, avery, robin];

        Items =
        [
            new(1, "The Glass Orchard", "Tess Hollowmere", "FIC", "F HOL"),
            new(2, "A Cartographer of Rain", "Celia Pondmere", "FIC", "F PON") { Loan = new(nora, CalendarDate(-14), CalendarDate(7)) },
            new(3, "Letters from the Reed House", "Ivo Marshfell", "MEM", "920 MAR", Annex) { Loan = new(nora, CalendarDate(-26), CalendarDate(-5)) },
            new(4, "The Lantern Index", "Evie Larkspur", "REF", "025 LAR") { Hold = new(nora, MainBranch, CalendarDate(5)) },
            new(5, "Far Shore Almanac", "Ari Shoalwick", "LOC", "917 SHO", Annex) { Missing = true },
            new(6, "The Quiet Signal", "Dorian Bellgrove", "AUD", "TAPE BEL", Annex) { Media = "004", RentalFee = 2.50m },
            new(7, "Small Museums of Snow", "Mara Cloudmere", "ART", "708 CLO", Annex)
                { Loan = new(devon, CalendarDate(-17), CalendarDate(4)), Hold = new(nora, MainBranch) },
            new(8, "Notes from a Moth Garden", "Jules Reedwren", "NAT", "595 REE")
                { Loan = new(nora, CalendarDate(-11), CalendarDate(10)), Hold = new(mira, MainBranch) },
            new(9, "Moss at the Edge of Town", "Nell Lichenford", "NAT", "588 LIC", Annex) { Loan = new(devon, CalendarDate(-10), CalendarDate(11)) },
            new(10, "Field Guide to Paper Kites", "Orin Vellum", "CRA", "745 VEL", Annex)
                { Loan = new(devon, CalendarDate(-22), CalendarDate(-1), RecalledOn: CalendarDate(-6)), Renewable = false },
            new(11, "Atlas of Unbuilt Bridges", "Lena Beamford", "ENG", "624 BEA", Annex) { Media = "009" }
        ];
        seededPatronCount = Patrons.Count;
        seededItemCount = Items.Count;

        foreach (var item in Items)
        {
            if (item.Loan is Loan loan)
            {
                item.RecordCirculation(loan.Borrowed, CirculationAction.Checkout);
            }
            else if (item.Hold?.PickupBy is not null)
            {
                item.RecordCirculation(now, CheckInAction(item.Location));
            }
        }

        nora.Fees.Add(new("2516041", FeeType.Overdue, "Overdue charge", Items[2], 5.00m));
        nora.Fees.Add(new("2516042", FeeType.Replacement, "Replacement charge", Items[4], 15.89m));
        robin.Fees.Add(new("2516043", FeeType.Other, "Registration fee", null, 2.00m));
    }

    internal Patron? CreatePatron(string barcode, DateTime registered)
    {
        var index = Patrons.Count - seededPatronCount;
        if (index >= GeneratedRecordLimit)
        {
            return null;
        }

        var name = FirstNames[index % FirstNames.Length] + " " + LastNames[index / FirstNames.Length % LastNames.Length];
        return new(Patrons.Count + 1, name, null, null, new(1992, 3, 12),
            FormattableString.Invariant($"{20 + index} Ferncap Lane"), registered) { Barcode = barcode };
    }

    internal Item? CreateItem(string barcode)
    {
        var index = Items.Count - seededItemCount;
        if (index >= GeneratedRecordLimit)
        {
            return null;
        }

        var (title, author, cutter) = BookSeries[index % BookSeries.Length];
        var volume = index / BookSeries.Length + 1;
        return new(Items.Count + 1, FormattableString.Invariant($"{title}, Vol. {volume}"), author, "FIC",
            FormattableString.Invariant($"F {cutter} {volume}")) { Barcode = barcode };
    }

    internal static CirculationAction CheckInAction(string branch) => branch == MainBranch
        ? CirculationAction.CheckInMain : CirculationAction.CheckInWillow;
}

internal sealed class Patron(int number, string name, string? username, string? pin, DateTime birthDate, string street, DateTime registered)
{
    internal string Barcode { get; init; } = (10000000000000L + number).ToString(CultureInfo.InvariantCulture);
    internal string Id { get; } = (42000 + number).ToString(CultureInfo.InvariantCulture);
    internal string Name { get; } = name;
    internal string? Username { get; } = username;
    internal string? Pin { get; } = pin;
    internal DateTime BirthDate { get; } = birthDate;
    internal DateTime Expires { get; } = registered.AddYears(3).AddDays(1).AddSeconds(-1);
    internal string Address { get; } = street + ", Fernwater ZZ 00000";
    internal string Email { get; } = (username ?? FormattableString.Invariant($"reader{number}")) + "@fernwater.example";
    internal string Phone { get; } = username is null ? "202-555-0199" : FormattableString.Invariant($"202-555-{100 + number:0000}");
    internal string Branch { get; init; } = DemoData.MainBranch;
    internal bool Blocked { get; init; }
    internal bool CardReportedLost { get; init; }
    internal decimal Credit { get; init; }
    internal List<Fee> Fees { get; } = [];
    internal decimal Balance => Fees.Sum(fee => fee.Balance);
    internal Dictionary<string, Payment> Payments { get; } = new(StringComparer.Ordinal);
}

internal sealed class Item(int number, string title, string author, string collection, string callNumber, string branch = DemoData.MainBranch)
{
    internal string Barcode { get; init; } = (20000000000000L + number).ToString(CultureInfo.InvariantCulture);
    internal string Title { get; } = title;
    internal string Collection { get; } = collection;
    internal string CallNumber { get; } = callNumber;
    internal string Branch { get; } = branch;
    internal string Location { get; set; } = branch;
    internal string Properties { get; set; } = $"Author {author} / {collection}";
    internal string Media { get; init; } = "001";
    internal bool Magnetic => Media == "004";
    internal bool Renewable { get; init; } = true;
    internal decimal RentalFee { get; init; }
    internal bool Missing { get; init; }
    internal Loan? Loan { get; set; }
    internal Hold? Hold { get; set; }
    internal string Destination => Hold?.Pickup ?? Branch;
    internal bool InTransit => Loan is null && Location != Destination;
    internal DateTimeOffset? LastCirculationDate { get; private set; }
    internal CirculationAction ActionsAtLastDate { get; private set; }

    internal void RecordCirculation(DateTimeOffset date, CirculationAction actions)
    {
        if (LastCirculationDate is null || date > LastCirculationDate)
        {
            LastCirculationDate = date;
            ActionsAtLastDate = actions;
        }
        else
        {
            // An online event can follow an offline report from a clock that is ahead.
            ActionsAtLastDate |= actions;
        }
    }
}

[Flags]
internal enum CirculationAction
{
    None = 0,
    Checkout = 1,
    Renew = 2,
    CheckInMain = 4,
    CheckInWillow = 8,
    CheckIn = CheckInMain | CheckInWillow
}

internal sealed record Loan(Patron Patron, DateTimeOffset Borrowed, DateTimeOffset Due, bool Renewed = false, DateTimeOffset? RecalledOn = null);
internal sealed record Hold(Patron Patron, string Pickup, DateTimeOffset? PickupBy = null);
internal sealed record Fee(string Id, string Type, string Description, Item? Item, decimal Balance);
internal sealed record Payment(string Type, string Method, string FeeId, decimal Amount);

internal static class FeeType
{
    internal const string Other = "01";
    internal const string Overdue = "04";
    internal const string Rental = "06";
    internal const string Replacement = "07";
}
