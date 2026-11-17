namespace Waypoint.Domain.Common;

/// <summary>
/// The ONE built-in table of indicative exchange rates (US dollars per unit of each currency), used when an
/// organization has not entered its own rate. ILLUSTRATIVE DATA: a real platform takes a daily feed from its
/// banking partner. Every document that converts money stores the rate it used, so editing this table never
/// changes an existing quote, claim or invoice.
/// </summary>
/// <remarks>
/// Integration note (journal chapter 90): the three modules were built in parallel and each shipped its own copy
/// of this table, with slightly different values. They now all read this one.
/// </remarks>
public static class ReferenceRates
{
    public const int Scale = 8;

    /// <summary>When these indicative rates were captured; shown next to every converted amount.</summary>
    public static readonly DateOnly AsOf = new(2026, 11, 2);

    private static readonly Dictionary<string, decimal> UsdPerUnit = new(StringComparer.Ordinal)
    {
        ["USD"] = 1m, ["EUR"] = 1.08m, ["GBP"] = 1.27m, ["CAD"] = 0.73m, ["AUD"] = 0.66m, ["SGD"] = 0.74m,
        ["INR"] = 0.012m, ["PHP"] = 0.0175m, ["BRL"] = 0.18m, ["MXN"] = 0.055m, ["NGN"] = 0.00065m, ["ZAR"] = 0.054m,
        ["PLN"] = 0.25m, ["CHF"] = 1.13m, ["SEK"] = 0.095m, ["AED"] = 0.2723m, ["JPY"] = 0.0066m, ["KRW"] = 0.00073m,
        ["KWD"] = 3.25m,
    };

    /// <summary>Units of <paramref name="to"/> per one unit of <paramref name="from"/>, through USD, to <see cref="Scale"/> places. Null if either is unknown.</summary>
    public static decimal? Find(string from, string to)
    {
        if (!UsdPerUnit.TryGetValue(from, out var source) || !UsdPerUnit.TryGetValue(to, out var target))
        {
            return null;
        }

        return from == to ? 1m : decimal.Round(source / target, Scale, MidpointRounding.AwayFromZero);
    }

    /// <summary>Like <see cref="Find"/>, for currencies already validated as known (throws otherwise).</summary>
    public static decimal Rate(string from, string to) =>
        Find(Currencies.Normalize(from), Currencies.Normalize(to)) ?? throw new DomainException("unknown_currency", $"No reference rate for {from}/{to}.");

    public static Money Convert(Money amount, string to) => amount.ConvertTo(to, Rate(amount.Currency, to));
}
