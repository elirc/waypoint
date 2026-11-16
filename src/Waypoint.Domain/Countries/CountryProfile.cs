using Waypoint.Domain.Common;

namespace Waypoint.Domain.Countries;

public enum PayFrequency
{
    Monthly,
    SemiMonthly,
    BiWeekly,
}

/// <summary>A percentage-of-salary contribution, optionally capped at an annual salary ceiling (local currency).</summary>
public sealed record ContributionRule(string Code, string Name, decimal Rate, decimal? AnnualSalaryCap = null);

/// <summary>Progressive bracket: income up to <see cref="UpTo"/> (annual, local currency) is taxed at <see cref="Rate"/>.</summary>
public sealed record TaxBracket(decimal UpTo, decimal Rate);

/// <summary>
/// Everything the platform knows about employing someone in a country.
/// ILLUSTRATIVE DATA: rates are simplified approximations for a demo product, not legal or tax advice.
/// A real EOR sources these from in-country counsel and versions them by effective date.
/// </summary>
public sealed record CountryProfile(
    string Code,
    string Name,
    string Currency,
    string Region,
    IReadOnlyList<ContributionRule> EmployerContributions,
    IReadOnlyList<ContributionRule> EmployeeContributions,
    IReadOnlyList<TaxBracket> IncomeTaxBrackets,
    decimal AnnualTaxFreeAllowance,
    int StatutoryAnnualLeaveDays,
    int PublicHolidays,
    int MaxProbationDays,
    int NoticePeriodDays,
    int SalaryMonthsPerYear,
    PayFrequency PayFrequency,
    decimal StandardWeeklyHours,
    bool EorSupported,
    IReadOnlyList<string> RequiredDocuments,
    string Notes);

public sealed record CostLine(string Code, string Name, Money Amount);

public sealed record EmployerCost(Money GrossSalary, IReadOnlyList<CostLine> Contributions)
{
    public Money TotalContributions => Money.Sum(Contributions.Select(c => c.Amount), GrossSalary.Currency);

    public Money TotalCost => GrossSalary + TotalContributions;
}

/// <summary>Pure statutory maths shared by quoting (People) and payroll (Pay). No I/O, no clock.</summary>
public static class StatutoryCalculator
{
    /// <summary>Employer on-costs for one year of <paramref name="annualGross"/> (local currency).</summary>
    public static EmployerCost EmployerCost(CountryProfile country, decimal annualGross)
    {
        var lines = Apply(country.EmployerContributions, annualGross, country.Currency);
        return new EmployerCost(new Money(annualGross, country.Currency).Rounded(), lines);
    }

    /// <summary>Employee-side social contributions for one year of <paramref name="annualGross"/>.</summary>
    public static IReadOnlyList<CostLine> EmployeeContributions(CountryProfile country, decimal annualGross) =>
        Apply(country.EmployeeContributions, annualGross, country.Currency);

    /// <summary>Annual income tax on <paramref name="annualTaxable"/> using the country's progressive brackets.</summary>
    public static Money IncomeTax(CountryProfile country, decimal annualTaxable)
    {
        var taxable = Math.Max(0m, annualTaxable - country.AnnualTaxFreeAllowance);
        var tax = 0m;
        var lower = 0m;
        foreach (var bracket in country.IncomeTaxBrackets)
        {
            if (taxable <= lower)
            {
                break;
            }

            var slice = Math.Min(taxable, bracket.UpTo) - lower;
            tax += slice * bracket.Rate;
            lower = bracket.UpTo;
        }

        return new Money(tax, country.Currency).Rounded();
    }

    private static List<CostLine> Apply(IReadOnlyList<ContributionRule> rules, decimal annualGross, string currency) =>
        rules.Select(rule =>
        {
            var basis = rule.AnnualSalaryCap is { } cap ? Math.Min(annualGross, cap) : annualGross;
            return new CostLine(rule.Code, rule.Name, new Money(basis * rule.Rate, currency).Rounded());
        }).ToList();
}
