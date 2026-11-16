using Waypoint.Domain.Common;
using Waypoint.Domain.Countries;

namespace Waypoint.Domain.TimeOff;

public enum LeaveType
{
    /// <summary>Paid holiday. The country's statutory minimum is the floor a policy cannot go below.</summary>
    Annual,
    Sick,
    Parental,
    /// <summary>Time away without pay. No balance; the days reach payroll as a deduction.</summary>
    Unpaid,
}

public static class LeaveTypes
{
    /// <summary>Paid types draw down an entitlement; unpaid leave has no balance to run out of.</summary>
    public static bool TracksBalance(LeaveType type) => type != LeaveType.Unpaid;

    /// <summary>Sickness and unpaid absence are often recorded after the fact; holiday and parental leave are planned.</summary>
    public static bool AllowsBackdating(LeaveType type) => type is LeaveType.Sick or LeaveType.Unpaid;

    public static readonly IReadOnlyList<LeaveType> WithBalance = [LeaveType.Annual, LeaveType.Sick, LeaveType.Parental];
}

/// <summary>What a worker in a country is entitled to for one leave type in one leave year (the calendar year).</summary>
public sealed record LeaveEntitlement(LeaveType Type, decimal AnnualDays, decimal CarryOverCapDays, bool IsDefault);

/// <summary>
/// Country-aware starting points used until an organization saves its own policy.
/// ILLUSTRATIVE: the annual figure is the catalogue's statutory floor (or a 15-day market norm where the law grants none).
/// </summary>
public static class LeaveDefaults
{
    public const decimal AnnualWhereNoStatutoryMinimum = 15m;

    public static LeaveEntitlement For(CountryProfile country, LeaveType type) => type switch
    {
        LeaveType.Annual => new(type, country.StatutoryAnnualLeaveDays > 0 ? country.StatutoryAnnualLeaveDays : AnnualWhereNoStatutoryMinimum, 5m, true),
        LeaveType.Sick => new(type, 10m, 0m, true),
        LeaveType.Parental => new(type, 60m, 0m, true),
        _ => new(type, 0m, 0m, true),
    };
}

/// <summary>An organization's override of the default entitlement for one country and leave type.</summary>
public sealed class LeavePolicy : TenantEntity
{
    public const decimal MaxDays = 366m;

    private LeavePolicy()
    {
    }

    public string CountryCode { get; private set; } = "";

    public LeaveType Type { get; private set; }

    public decimal AnnualDays { get; private set; }

    /// <summary>The most unused days that roll into the next leave year. Zero means "use it or lose it".</summary>
    public decimal CarryOverCapDays { get; private set; }

    public static LeavePolicy Create(Guid organizationId, string countryCode, LeaveType type, decimal annualDays, decimal carryOverCapDays)
    {
        var policy = new LeavePolicy
        {
            OrganizationId = organizationId,
            CountryCode = CountryCatalog.Get(countryCode).Code,
            Type = type,
        };
        policy.Change(annualDays, carryOverCapDays);
        return policy;
    }

    public void Change(decimal annualDays, decimal carryOverCapDays)
    {
        Guard.Against(!LeaveTypes.TracksBalance(Type), "no_policy_for_unpaid", "Unpaid leave has no entitlement to configure.");
        Guard.Against(annualDays is < 0m or > MaxDays, "invalid_days", $"Days per year must be between 0 and {MaxDays:0}.");
        Guard.Against(!IsHalfDayStep(annualDays) || !IsHalfDayStep(carryOverCapDays), "invalid_days", "Use whole or half days.");
        Guard.Against(carryOverCapDays < 0m || carryOverCapDays > annualDays, "invalid_carry_over", "The carry-over cap must be between 0 and the annual entitlement.");
        var floor = StatutoryFloor(CountryCode, Type);
        Guard.Against(annualDays < floor, "below_statutory_minimum",
            $"{CountryCatalog.Get(CountryCode).Name} requires at least {floor:0.#} days of annual leave. A policy can be more generous, never less.");
        AnnualDays = annualDays;
        CarryOverCapDays = carryOverCapDays;
    }

    public LeaveEntitlement ToEntitlement() => new(Type, AnnualDays, CarryOverCapDays, false);

    /// <summary>The legal minimum for the type in the country (only annual leave has one in this catalogue).</summary>
    public static decimal StatutoryFloor(string countryCode, LeaveType type) =>
        type == LeaveType.Annual ? CountryCatalog.Get(countryCode).StatutoryAnnualLeaveDays : 0m;

    public static bool IsHalfDayStep(decimal days) => days * 2m == Math.Floor(days * 2m);
}

/// <summary>
/// A small public-holiday calendar: fixed-date national holidays only.
/// ILLUSTRATIVE: moving feasts (Easter, Thanksgiving, lunar new year) and regional holidays are left out on purpose —
/// see docs/journal/30 for why, and the exercise that adds them.
/// </summary>
public static class HolidayCalendar
{
    private static readonly Dictionary<string, (int Month, int Day, string Name)[]> Fixed = new(StringComparer.Ordinal)
    {
        ["US"] = [(1, 1, "New Year's Day"), (6, 19, "Juneteenth"), (7, 4, "Independence Day"), (11, 11, "Veterans Day"), (12, 25, "Christmas Day")],
        ["GB"] = [(1, 1, "New Year's Day"), (12, 25, "Christmas Day"), (12, 26, "Boxing Day")],
        ["DE"] = [(1, 1, "Neujahr"), (5, 1, "Tag der Arbeit"), (10, 3, "Tag der Deutschen Einheit"), (12, 25, "1. Weihnachtstag"), (12, 26, "2. Weihnachtstag")],
        ["FR"] = [(1, 1, "Jour de l'An"), (5, 1, "Fête du Travail"), (5, 8, "Victoire 1945"), (7, 14, "Fête nationale"), (8, 15, "Assomption"), (11, 1, "Toussaint"), (11, 11, "Armistice"), (12, 25, "Noël")],
        ["ES"] = [(1, 1, "Año Nuevo"), (1, 6, "Epifanía"), (5, 1, "Día del Trabajador"), (8, 15, "Asunción"), (10, 12, "Fiesta Nacional"), (11, 1, "Todos los Santos"), (12, 6, "Día de la Constitución"), (12, 8, "Inmaculada Concepción"), (12, 25, "Navidad")],
        ["NL"] = [(1, 1, "Nieuwjaarsdag"), (4, 27, "Koningsdag"), (12, 25, "Eerste Kerstdag"), (12, 26, "Tweede Kerstdag")],
        ["CA"] = [(1, 1, "New Year's Day"), (7, 1, "Canada Day"), (12, 25, "Christmas Day"), (12, 26, "Boxing Day")],
        ["AU"] = [(1, 1, "New Year's Day"), (1, 26, "Australia Day"), (4, 25, "Anzac Day"), (12, 25, "Christmas Day"), (12, 26, "Boxing Day")],
        ["IN"] = [(1, 26, "Republic Day"), (8, 15, "Independence Day"), (10, 2, "Gandhi Jayanti"), (12, 25, "Christmas Day")],
        ["PH"] = [(1, 1, "New Year's Day"), (4, 9, "Araw ng Kagitingan"), (5, 1, "Labor Day"), (6, 12, "Independence Day"), (11, 1, "All Saints' Day"), (11, 30, "Bonifacio Day"), (12, 25, "Christmas Day"), (12, 30, "Rizal Day")],
        ["BR"] = [(1, 1, "Confraternização Universal"), (4, 21, "Tiradentes"), (5, 1, "Dia do Trabalho"), (9, 7, "Independência"), (10, 12, "Nossa Senhora Aparecida"), (11, 2, "Finados"), (11, 15, "Proclamação da República"), (12, 25, "Natal")],
        ["MX"] = [(1, 1, "Año Nuevo"), (5, 1, "Día del Trabajo"), (9, 16, "Día de la Independencia"), (12, 25, "Navidad")],
        ["JP"] = [(1, 1, "New Year's Day"), (2, 11, "National Foundation Day"), (2, 23, "Emperor's Birthday"), (4, 29, "Showa Day"), (5, 3, "Constitution Memorial Day"), (5, 4, "Greenery Day"), (5, 5, "Children's Day"), (8, 11, "Mountain Day"), (11, 3, "Culture Day"), (11, 23, "Labour Thanksgiving Day")],
        ["SG"] = [(1, 1, "New Year's Day"), (5, 1, "Labour Day"), (8, 9, "National Day"), (12, 25, "Christmas Day")],
        ["NG"] = [(1, 1, "New Year's Day"), (5, 1, "Workers' Day"), (6, 12, "Democracy Day"), (10, 1, "Independence Day"), (12, 25, "Christmas Day"), (12, 26, "Boxing Day")],
    };

    public static IReadOnlyList<(DateOnly Date, string Name)> For(string? countryCode, int year) =>
        countryCode is not null && Fixed.TryGetValue(countryCode.Trim().ToUpperInvariant(), out var days)
            ? days.Select(d => (new DateOnly(year, d.Month, d.Day), d.Name)).ToList()
            : [];

    public static string? NameOf(string? countryCode, DateOnly date)
    {
        if (countryCode is null || !Fixed.TryGetValue(countryCode.Trim().ToUpperInvariant(), out var days))
        {
            return null;
        }

        foreach (var day in days)
        {
            if (day.Month == date.Month && day.Day == date.Day)
            {
                return day.Name;
            }
        }

        return null;
    }

    public static bool IsHoliday(string? countryCode, DateOnly date) => NameOf(countryCode, date) is not null;
}

/// <summary>One calendar day of a leave request and how much of it is taken (1 or 0.5).</summary>
public sealed record LeaveDayPart(DateOnly Date, decimal Fraction);

/// <summary>Pure leave maths: working days, proration, carry-over. No I/O, no clock.</summary>
public static class LeaveCalculator
{
    public static bool IsWorkingDay(string countryCode, DateOnly date) =>
        date.DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday) && !HolidayCalendar.IsHoliday(countryCode, date);

    /// <summary>
    /// The working days in the inclusive range, skipping weekends and the country's public holidays.
    /// <paramref name="startsAtMidday"/> halves the first day, <paramref name="endsAtMidday"/> halves the last.
    /// </summary>
    public static IReadOnlyList<LeaveDayPart> WorkingDays(string countryCode, DateOnly start, DateOnly end, bool startsAtMidday = false, bool endsAtMidday = false)
    {
        var parts = new List<LeaveDayPart>();
        for (var date = start; date <= end; date = date.AddDays(1))
        {
            if (!IsWorkingDay(countryCode, date))
            {
                continue;
            }

            var fraction = 1m;
            if ((date == start && startsAtMidday) || (date == end && endsAtMidday))
            {
                fraction = 0.5m;
            }

            parts.Add(new LeaveDayPart(date, fraction));
        }

        return parts;
    }

    /// <summary>
    /// Upfront grant for a leave year. Someone who starts part-way through the year gets the share of the year
    /// that is left, rounded UP to a half day (rounding never takes leave away from the worker).
    /// </summary>
    public static decimal ProratedEntitlement(decimal annualDays, DateOnly startDate, int leaveYear)
    {
        if (startDate.Year < leaveYear)
        {
            return annualDays;
        }

        if (startDate.Year > leaveYear)
        {
            return 0m;
        }

        var daysInYear = DateTime.IsLeapYear(leaveYear) ? 366m : 365m;
        var remaining = new DateOnly(leaveYear, 12, 31).DayNumber - startDate.DayNumber + 1;
        var raw = annualDays * remaining / daysInYear;
        return Math.Min(annualDays, Math.Ceiling(raw * 2m) / 2m);
    }

    /// <summary>Unused days that move into the next year: never negative, never more than the cap.</summary>
    public static decimal CarryOver(decimal remainingDays, decimal capDays) =>
        Math.Clamp(remainingDays, 0m, Math.Max(0m, capDays));
}
