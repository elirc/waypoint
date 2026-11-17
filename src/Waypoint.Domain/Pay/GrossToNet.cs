using System.Globalization;
using Waypoint.Domain.Common;
using Waypoint.Domain.Countries;

namespace Waypoint.Domain.Pay;

/// <summary>Where a line sits on the payslip. The order of the members is the order the sections are printed in.</summary>
public enum PayLineCategory
{
    /// <summary>Taxable pay. Unpaid leave appears here as a negative line so gross is visibly reduced.</summary>
    Earning,
    /// <summary>Employee-side social contributions withheld from gross.</summary>
    EmployeeContribution,
    IncomeTax,
    /// <summary>Taken from net pay after tax (benefit premiums, advances, overpayment recovery).</summary>
    Deduction,
    /// <summary>Non-taxable repayment of money the worker spent. Added to net, never to gross.</summary>
    Reimbursement,
    /// <summary>Paid by the employer on top of gross. Never reduces the employee's pay; shown for transparency and billed to the client.</summary>
    EmployerContribution,
}

/// <summary>The engine's own input vocabulary (the Domain cannot see the application's payroll-input seam).</summary>
public enum PayItemKind
{
    Earning,
    Reimbursement,
    Deduction,
    UnpaidLeaveDays,
}

/// <summary>One variable input for one worker in one period. <see cref="Amount"/> is already in the pay currency.</summary>
public sealed record PayItem(PayItemKind Kind, string Code, string Description, decimal Amount, decimal Quantity = 0m, string? SourceType = null, Guid? SourceId = null);

public sealed record PayLine(PayLineCategory Category, string Code, string Description, Money Amount, decimal? Quantity = null, string? SourceType = null, Guid? SourceId = null);

public sealed record GrossToNetInput(
    CountryProfile Country,
    decimal AnnualSalary,
    PayPeriod Period,
    DateOnly EmploymentStart,
    DateOnly? EmploymentEnd,
    IReadOnlyList<PayItem> Items);

public sealed record GrossToNetResult(
    string Currency,
    int WorkingDays,
    int PaidDays,
    decimal UnpaidLeaveDays,
    IReadOnlyList<PayLine> Lines,
    Money Gross,
    Money EmployeeContributions,
    Money IncomeTax,
    Money OtherDeductions,
    Money Reimbursements,
    Money Net,
    Money EmployerContributions,
    Money TotalCost)
{
    public bool IsProrated => PaidDays != WorkingDays || UnpaidLeaveDays > 0m;
}

/// <summary>
/// Gross-to-net for one EOR employee and one monthly period. Pure: same input, same output, no clock, no I/O.
///
/// THE METHOD (and its stated simplifications — see docs/journal/21-gross-to-net-engine.md):
/// 1. Base pay = annual salary / salary months per year, prorated by working days (Mon–Fri) the person was employed in the month.
/// 2. Gross = base − unpaid leave + extra salary instalment (13th/14th month) + taxable earnings.
/// 3. Statutory amounts are computed by ANNUALISING the month's gross (× 12), applying the annual rules of
///    <see cref="StatutoryCalculator"/>, and dividing by 12. Each month stands alone (non-cumulative), so a bonus month is
///    taxed as if every month were a bonus month. Real payrolls use cumulative or table-based withholding per country.
/// 4. Income tax base = annualised gross − annualised employee social contributions.
/// 5. Net = gross − employee contributions − income tax − deductions + reimbursements.
/// 6. Every line is rounded to the currency's minor unit BEFORE it is summed, so the payslip always adds up to the cent (or the yen).
/// </summary>
public static class GrossToNetCalculator
{
    public const int PeriodsPerYear = 12;

    public const string BaseCode = "BASE";
    public const string UnpaidLeaveCode = "UNPAID_LEAVE";
    public const string ExtraSalaryCode = "EXTRA_SALARY";
    public const string IncomeTaxCode = "INCOME_TAX";

    public static GrossToNetResult Calculate(GrossToNetInput input)
    {
        var country = input.Country;
        var currency = country.Currency;
        var period = input.Period;
        Guard.Against(input.AnnualSalary <= 0m, "invalid_salary", "Annual salary must be greater than zero.");

        var paidFrom = input.EmploymentStart > period.Start ? input.EmploymentStart : period.Start;
        var paidTo = input.EmploymentEnd is { } end && end < period.End ? end : period.End;
        Guard.Against(paidFrom > paidTo, "not_employed_in_period", $"The employee is not employed during {period.Label}.");

        var workingDays = period.WorkingDays;
        var paidDays = PayrollCalendar.WorkingDaysBetween(paidFrom, paidTo);
        var lines = new List<PayLine>();

        // One division at the end keeps the intermediate value exact for as long as decimal allows.
        Money Share(decimal days) => Round(input.AnnualSalary * days / (country.SalaryMonthsPerYear * workingDays), currency);

        var prorated = paidDays != workingDays;
        lines.Add(new PayLine(
            PayLineCategory.Earning,
            BaseCode,
            prorated ? $"Base salary ({paidDays} of {workingDays} working days)" : "Base salary",
            Share(paidDays),
            paidDays));

        // Unpaid leave can never take more than the days that were payable in the first place.
        var unpaidRemaining = (decimal)paidDays;
        var unpaidTotal = 0m;
        foreach (var item in input.Items.Where(i => i.Kind == PayItemKind.UnpaidLeaveDays))
        {
            Guard.Against(item.Quantity < 0m, "invalid_pay_item", $"Unpaid leave days cannot be negative ({item.Description}).");
            var days = Math.Min(item.Quantity, unpaidRemaining);
            if (days <= 0m)
            {
                continue;
            }

            // Cumulative rounding: each line is the difference of two rounded running totals, so several leave
            // lines can never add up to more than the base pay they are taken from (no negative gross by a cent).
            var amount = Share(unpaidTotal + days) - Share(unpaidTotal);
            unpaidRemaining -= days;
            unpaidTotal += days;
            lines.Add(new PayLine(PayLineCategory.Earning, UnpaidLeaveCode, $"{item.Description} ({Days(days)} unpaid)", -amount, days, item.SourceType, item.SourceId));
        }

        if (ExtraInstalmentName(country, period.Month) is { } instalment)
        {
            lines.Add(new PayLine(PayLineCategory.Earning, ExtraSalaryCode, instalment, Share(paidDays)));
        }

        foreach (var item in input.Items.Where(i => i.Kind == PayItemKind.Earning))
        {
            lines.Add(Positive(PayLineCategory.Earning, item, currency));
        }

        var gross = Total(lines, PayLineCategory.Earning, currency);
        var annualGross = gross.Amount * PeriodsPerYear;

        var annualEmployeeContributions = 0m;
        foreach (var contribution in StatutoryCalculator.EmployeeContributions(country, annualGross))
        {
            annualEmployeeContributions += contribution.Amount.Amount;
            lines.Add(new PayLine(PayLineCategory.EmployeeContribution, contribution.Code, contribution.Name, Round(contribution.Amount.Amount / PeriodsPerYear, currency)));
        }

        var annualTax = StatutoryCalculator.IncomeTax(country, annualGross - annualEmployeeContributions);
        lines.Add(new PayLine(PayLineCategory.IncomeTax, IncomeTaxCode, "Income tax", Round(annualTax.Amount / PeriodsPerYear, currency)));

        foreach (var item in input.Items.Where(i => i.Kind == PayItemKind.Deduction))
        {
            lines.Add(Positive(PayLineCategory.Deduction, item, currency));
        }

        foreach (var item in input.Items.Where(i => i.Kind == PayItemKind.Reimbursement))
        {
            lines.Add(Positive(PayLineCategory.Reimbursement, item, currency));
        }

        foreach (var contribution in StatutoryCalculator.EmployerCost(country, annualGross).Contributions)
        {
            lines.Add(new PayLine(PayLineCategory.EmployerContribution, contribution.Code, contribution.Name, Round(contribution.Amount.Amount / PeriodsPerYear, currency)));
        }

        var employeeContributions = Total(lines, PayLineCategory.EmployeeContribution, currency);
        var incomeTax = Total(lines, PayLineCategory.IncomeTax, currency);
        var deductions = Total(lines, PayLineCategory.Deduction, currency);
        var reimbursements = Total(lines, PayLineCategory.Reimbursement, currency);
        var employerContributions = Total(lines, PayLineCategory.EmployerContribution, currency);
        var net = gross - employeeContributions - incomeTax - deductions + reimbursements;
        var totalCost = gross + reimbursements + employerContributions;

        return new GrossToNetResult(currency, workingDays, paidDays, unpaidTotal, lines, gross, employeeContributions, incomeTax, deductions, reimbursements, net, employerContributions, totalCost);
    }

    /// <summary>
    /// Countries that split the annual salary into 13 or 14 instalments pay the extra ones in fixed months:
    /// the 13th in December; the 14th in June. Returns the line's name when <paramref name="month"/> carries one.
    /// </summary>
    public static string? ExtraInstalmentName(CountryProfile country, int month) => country.SalaryMonthsPerYear switch
    {
        13 when month == 12 => "13th-month salary",
        14 when month == 12 => "Extra salary instalment (December)",
        14 when month == 6 => "Extra salary instalment (June)",
        _ => null,
    };

    private static PayLine Positive(PayLineCategory category, PayItem item, string currency)
    {
        Guard.Against(item.Amount <= 0m, "invalid_pay_item", $"'{item.Description}' must have an amount greater than zero.");
        return new PayLine(category, item.Code, item.Description, Round(item.Amount, currency), null, item.SourceType, item.SourceId);
    }

    private static Money Total(IEnumerable<PayLine> lines, PayLineCategory category, string currency) =>
        Money.Sum(lines.Where(l => l.Category == category).Select(l => l.Amount), currency);

    private static Money Round(decimal amount, string currency) => new Money(amount, currency).Rounded();

    private static string Days(decimal days) => days == 1m ? "1 day" : days.ToString("0.##", CultureInfo.InvariantCulture) + " days";
}
