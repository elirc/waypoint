using System.Globalization;
using Waypoint.Domain.Common;

namespace Waypoint.Domain.Pay;

/// <summary>
/// A calendar month of pay. Waypoint runs payroll monthly in every country (a deliberate simplification:
/// the country's customary frequency is shown in country guides but not modelled in the engine).
/// </summary>
public readonly record struct PayPeriod
{
    public PayPeriod(int year, int month)
    {
        Guard.Against(year is < 2000 or > 2100, "invalid_period", "The payroll year must be between 2000 and 2100.");
        Guard.Against(month is < 1 or > 12, "invalid_period", "The payroll month must be between 1 and 12.");
        Year = year;
        Month = month;
    }

    public int Year { get; }

    public int Month { get; }

    public DateOnly Start => new(Year, Month, 1);

    public DateOnly End => new(Year, Month, DateTime.DaysInMonth(Year, Month));

    public PayPeriod Previous => Month == 1 ? new PayPeriod(Year - 1, 12) : new PayPeriod(Year, Month - 1);

    public PayPeriod Next => Month == 12 ? new PayPeriod(Year + 1, 1) : new PayPeriod(Year, Month + 1);

    /// <summary>Months since year 0 — lets two periods be compared or subtracted as plain integers.</summary>
    public int Index => (Year * 12) + (Month - 1);

    /// <summary>Monday-to-Friday days in the month. Public holidays are paid days, so they are not subtracted.</summary>
    public int WorkingDays => PayrollCalendar.WorkingDaysBetween(Start, End);

    /// <summary>"November 2026".</summary>
    public string Label => Start.ToString("MMMM yyyy", CultureInfo.InvariantCulture);

    public static PayPeriod Containing(DateOnly date) => new(date.Year, date.Month);

    public override string ToString() => $"{Year:D4}-{Month:D2}";
}

/// <summary>Calendar rules of the payroll cycle. Pure functions of dates — no clock.</summary>
public static class PayrollCalendar
{
    /// <summary>Day of the month after which new inputs (leave, expenses, bonuses) roll into the next run.</summary>
    public const int CutOffDay = 20;

    public static bool IsWorkingDay(DateOnly date) => date.DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday);

    /// <summary>Monday-to-Friday days in the inclusive range; 0 if <paramref name="from"/> is after <paramref name="to"/>.</summary>
    public static int WorkingDaysBetween(DateOnly from, DateOnly to)
    {
        if (from > to)
        {
            return 0;
        }

        var totalDays = to.DayNumber - from.DayNumber + 1;
        var fullWeeks = totalDays / 7;
        var count = fullWeeks * 5;
        var cursor = from.AddDays(fullWeeks * 7);
        while (cursor <= to)
        {
            if (IsWorkingDay(cursor))
            {
                count++;
            }

            cursor = cursor.AddDays(1);
        }

        return count;
    }

    /// <summary>Inputs must be approved by the end of this day: the 20th, moved back to Friday if it falls on a weekend.</summary>
    public static DateOnly CutOffDate(PayPeriod period) => PreviousWorkingDay(new DateOnly(period.Year, period.Month, CutOffDay));

    /// <summary>Employees are paid on the last working day of the month.</summary>
    public static DateOnly PayDate(PayPeriod period) => PreviousWorkingDay(period.End);

    private static DateOnly PreviousWorkingDay(DateOnly date)
    {
        while (!IsWorkingDay(date))
        {
            date = date.AddDays(-1);
        }

        return date;
    }
}
