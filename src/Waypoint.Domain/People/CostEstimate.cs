using Waypoint.Domain.Common;
using Waypoint.Domain.Countries;

namespace Waypoint.Domain.People;

/// <summary>Indicative rates for quotes: a view of the shared <see cref="ReferenceRates"/> table. Use cases prefer the organization's own rate through IFxRates.</summary>
public static class ReferenceFx
{
    public static DateOnly AsOf => ReferenceRates.AsOf;

    public static decimal Rate(string from, string to) => ReferenceRates.Rate(from, to);
}
/// <summary>Waypoint's own price list. Fees are set in USD and converted to the client's billing currency for display.</summary>
public static class FeeSchedule
{
    public const decimal EorMonthlyUsd = 599m;

    public const decimal ContractorMonthlyUsd = 49m;

    public static Money MonthlyFee(Workforce.WorkerType type, string billingCurrency) =>
        new Money(type == Workforce.WorkerType.EorEmployee ? EorMonthlyUsd : ContractorMonthlyUsd, "USD")
            .ConvertTo(billingCurrency, ReferenceFx.Rate("USD", billingCurrency));
}

/// <summary>
/// What it costs a client to employ one person for a year through the Employer of Record.
/// Local-currency figures are statutory facts; billing-currency figures are those facts converted at <see cref="FxRate"/>.
/// </summary>
public sealed record CostEstimate(
    string CountryCode,
    string BillingCurrency,
    decimal FxRate,
    Money AnnualGross,
    IReadOnlyList<CostLine> Contributions,
    Money AnnualContributions,
    Money AnnualEmploymentCost,
    Money MonthlyEmploymentCost,
    Money MonthlyFee,
    Money AnnualFee,
    Money AnnualEmploymentCostBilling,
    Money MonthlyEmploymentCostBilling,
    Money TotalMonthlyBilling,
    Money TotalAnnualBilling,
    int SalaryInstalments)
{
    public string LocalCurrency => AnnualGross.Currency;
}

/// <summary>Pure quote maths on top of <see cref="StatutoryCalculator"/>. No I/O, no clock: the FX rate and fee are inputs.</summary>
public static class EmploymentCostCalculator
{
    public const decimal MaxAnnualGross = 1_000_000_000_000m;

    /// <param name="fxRate">Units of <paramref name="billingCurrency"/> per one unit of the country's currency.</param>
    /// <param name="monthlyFee">Waypoint's management fee per month, already in the billing currency.</param>
    public static CostEstimate Calculate(CountryProfile country, decimal annualGross, string billingCurrency, decimal fxRate, Money monthlyFee)
    {
        Guard.Against(annualGross <= 0m || annualGross > MaxAnnualGross, "invalid_salary", "Annual gross salary must be greater than zero.");
        Guard.Against(fxRate <= 0m, "invalid_fx_rate", "FX rate must be positive.");
        var billing = Currencies.Normalize(billingCurrency);
        Guard.Against(monthlyFee.Currency != billing, "currency_mismatch", "The management fee must be in the billing currency.");
        Guard.Against(monthlyFee.Amount < 0m, "invalid_fee", "The management fee cannot be negative.");

        var employer = StatutoryCalculator.EmployerCost(country, annualGross);
        var annualCost = employer.TotalCost;

        // Annual figures are the source of truth. Monthly figures are annual / 12, rounded once, for budgeting:
        // twelve rounded months need not add back up to the annual number, and the UI says so.
        var monthlyCost = (annualCost / 12m).Rounded();
        var annualCostBilling = annualCost.ConvertTo(billing, fxRate);
        var monthlyCostBilling = (annualCostBilling / 12m).Rounded();
        var fee = monthlyFee.Rounded();
        var annualFee = (fee * 12m).Rounded();

        return new CostEstimate(
            country.Code, billing, fxRate,
            employer.GrossSalary, employer.Contributions, employer.TotalContributions,
            annualCost, monthlyCost,
            fee, annualFee,
            annualCostBilling, monthlyCostBilling,
            monthlyCostBilling + fee, annualCostBilling + annualFee,
            country.SalaryMonthsPerYear);
    }
}
