using Waypoint.Domain.Common;

namespace Waypoint.Domain.Pay;

/// <summary>
/// "From <see cref="EffectiveFrom"/> onwards, 1 <see cref="BaseCurrency"/> = <see cref="Rate"/> <see cref="QuoteCurrency"/>."
/// Rows are facts: a new rate is a new row with a later date, never an edit. Documents copy the rate they used,
/// so adding a row can never change an invoice that already exists.
/// </summary>
public sealed class FxRate : TenantEntity
{
    /// <summary>Rates are stored and applied with eight decimal places (JPY→USD is about 0.0066).</summary>
    public const int Scale = 8;

    private FxRate()
    {
    }

    public string BaseCurrency { get; private set; } = "";

    public string QuoteCurrency { get; private set; } = "";

    public decimal Rate { get; private set; }

    public DateOnly EffectiveFrom { get; private set; }

    public string? Note { get; private set; }

    public Guid? CreatedByUserId { get; private set; }

    public static FxRate Create(Guid organizationId, string baseCurrency, string quoteCurrency, decimal rate, DateOnly effectiveFrom, string? note, Guid? createdByUserId)
    {
        var from = Currencies.Normalize(baseCurrency);
        var to = Currencies.Normalize(quoteCurrency);
        Guard.Against(from == to, "same_currency", "A rate needs two different currencies.");
        Guard.Against(rate <= 0m, "invalid_fx_rate", "FX rate must be positive.");
        Guard.Against(decimal.Round(rate, Scale) != rate, "invalid_fx_rate", $"FX rates can have at most {Scale} decimal places.");
        Guard.Against(rate > 1_000_000m, "invalid_fx_rate", "That rate is implausibly large.");
        return new FxRate
        {
            OrganizationId = organizationId,
            BaseCurrency = from,
            QuoteCurrency = to,
            Rate = rate,
            EffectiveFrom = effectiveFrom,
            Note = string.IsNullOrWhiteSpace(note) ? null : Guard.NotBlank(note, "Note", 200),
            CreatedByUserId = createdByUserId,
        };
    }

    /// <summary>A rate that has not taken effect yet was never used on a document, so it may still be withdrawn.</summary>
    public void EnsureRemovable(DateOnly today) =>
        Guard.Against(EffectiveFrom <= today, "rate_in_effect", "A rate that is already in effect cannot be removed. Add a newer rate instead.");
}

/// <summary>The rate applied to one conversion, with where it came from. This is what a document stores.</summary>
public sealed record FxQuote(string BaseCurrency, string QuoteCurrency, decimal Rate, DateOnly EffectiveFrom, string Source)
{
    public const string SourceIdentity = "same currency";
    public const string SourceOrganization = "organization rate";
    public const string SourceReference = "reference rate";

    public static FxQuote Identity(string currency, DateOnly on) => new(currency, currency, 1m, on, SourceIdentity);

    public Money Convert(Money amount)
    {
        Guard.Against(amount.Currency != BaseCurrency, "currency_mismatch", $"This rate converts {BaseCurrency}, not {amount.Currency}.");
        return amount.ConvertTo(QuoteCurrency, Rate);
    }
}

/// <summary>
/// Built-in fallback rates (units of USD per 1 unit of the currency) so a brand-new organization can be billed
/// before anyone has entered a rate. ILLUSTRATIVE DATA, like the country catalogue: a real platform takes a daily
/// feed from its banking partner and adds its FX margin. All arithmetic is <c>decimal</c>.
/// </summary>
public static class ReferenceFxRates
{
    public static readonly DateOnly AsOf = new(2026, 1, 1);

    private static readonly Dictionary<string, decimal> UsdPerUnit = new(StringComparer.Ordinal)
    {
        ["USD"] = 1m, ["EUR"] = 1.08m, ["GBP"] = 1.27m, ["CAD"] = 0.73m, ["AUD"] = 0.66m, ["SGD"] = 0.74m,
        ["INR"] = 0.012m, ["PHP"] = 0.0175m, ["BRL"] = 0.18m, ["MXN"] = 0.055m, ["NGN"] = 0.00065m, ["ZAR"] = 0.054m,
        ["PLN"] = 0.25m, ["CHF"] = 1.13m, ["SEK"] = 0.095m, ["AED"] = 0.2723m, ["JPY"] = 0.0066m, ["KRW"] = 0.00073m,
        ["KWD"] = 3.25m,
    };

    /// <summary>The cross rate through USD, rounded to <see cref="FxRate.Scale"/> places. Null if either currency is unknown.</summary>
    public static decimal? Find(string baseCurrency, string quoteCurrency)
    {
        if (!UsdPerUnit.TryGetValue(baseCurrency, out var from) || !UsdPerUnit.TryGetValue(quoteCurrency, out var to))
        {
            return null;
        }

        return baseCurrency == quoteCurrency ? 1m : decimal.Round(from / to, FxRate.Scale, MidpointRounding.AwayFromZero);
    }
}
