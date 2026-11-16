using System.Globalization;

namespace Waypoint.Domain.Common;

/// <summary>
/// An amount in a specific currency. Always <c>decimal</c>, never floating point.
/// Arithmetic between different currencies throws; convert explicitly with <see cref="ConvertTo"/>.
/// </summary>
public readonly record struct Money
{
    public Money(decimal amount, string currency)
    {
        Amount = amount;
        Currency = Currencies.Normalize(currency);
    }

    public decimal Amount { get; init; }

    public string Currency { get; init; }

    public static Money Zero(string currency) => new(0m, currency);

    public bool IsZero => Amount == 0m;

    /// <summary>Rounds to the currency's minor unit (2 for USD, 0 for JPY, 3 for KWD), half away from zero.</summary>
    public Money Rounded() => new(Math.Round(Amount, Currencies.DecimalPlaces(Currency), MidpointRounding.AwayFromZero), Currency);

    /// <summary>The amount as an integer number of minor units (cents, yen, fils) — what payment rails want.</summary>
    public long ToMinorUnits()
    {
        var factor = (decimal)Math.Pow(10, Currencies.DecimalPlaces(Currency));
        return (long)Math.Round(Amount * factor, 0, MidpointRounding.AwayFromZero);
    }

    public static Money FromMinorUnits(long minorUnits, string currency)
    {
        var factor = (decimal)Math.Pow(10, Currencies.DecimalPlaces(currency));
        return new Money(minorUnits / factor, currency);
    }

    /// <summary>Converts using <paramref name="rate"/> = units of <paramref name="toCurrency"/> per 1 unit of this currency.</summary>
    public Money ConvertTo(string toCurrency, decimal rate)
    {
        if (rate <= 0m)
        {
            throw new DomainException("invalid_fx_rate", "FX rate must be positive.");
        }

        // Always a fresh, rounded value — even for same-currency "conversions".
        return new Money(Amount * rate, toCurrency).Rounded();
    }

    public static Money operator +(Money a, Money b) => new(a.Amount + Same(a, b).Amount, a.Currency);

    public static Money operator -(Money a, Money b) => new(a.Amount - Same(a, b).Amount, a.Currency);

    public static Money operator *(Money a, decimal factor) => new(a.Amount * factor, a.Currency);

    public static Money operator /(Money a, decimal divisor) => new(a.Amount / divisor, a.Currency);

    public static Money operator -(Money a) => new(-a.Amount, a.Currency);

    public static Money Sum(IEnumerable<Money> items, string currency) =>
        items.Aggregate(Zero(currency), (acc, m) => acc + m);

    /// <summary>"1,234.50 USD" / "150,000 JPY". Culture-invariant so server logs and exports are stable.</summary>
    public override string ToString() =>
        $"{Amount.ToString("N" + Currencies.DecimalPlaces(Currency), CultureInfo.InvariantCulture)} {Currency}";

    private static Money Same(Money a, Money b)
    {
        if (!string.Equals(a.Currency, b.Currency, StringComparison.Ordinal))
        {
            throw new DomainException("currency_mismatch", $"Cannot combine {a.Currency} and {b.Currency} without an FX conversion.");
        }

        return b;
    }
}

/// <summary>ISO 4217 facts the platform needs. Unknown codes are rejected rather than guessed.</summary>
public static class Currencies
{
    private static readonly Dictionary<string, (string Name, int Decimals)> Known = new(StringComparer.Ordinal)
    {
        ["USD"] = ("US Dollar", 2), ["EUR"] = ("Euro", 2), ["GBP"] = ("Pound Sterling", 2),
        ["CAD"] = ("Canadian Dollar", 2), ["AUD"] = ("Australian Dollar", 2), ["SGD"] = ("Singapore Dollar", 2),
        ["INR"] = ("Indian Rupee", 2), ["PHP"] = ("Philippine Peso", 2), ["BRL"] = ("Brazilian Real", 2),
        ["MXN"] = ("Mexican Peso", 2), ["NGN"] = ("Nigerian Naira", 2), ["ZAR"] = ("South African Rand", 2),
        ["PLN"] = ("Polish Zloty", 2), ["CHF"] = ("Swiss Franc", 2), ["SEK"] = ("Swedish Krona", 2),
        ["AED"] = ("UAE Dirham", 2), ["JPY"] = ("Japanese Yen", 0), ["KRW"] = ("South Korean Won", 0),
        ["KWD"] = ("Kuwaiti Dinar", 3),
    };

    public static IReadOnlyCollection<string> All => Known.Keys;

    public static bool IsKnown(string? code) => code is not null && Known.ContainsKey(code.Trim().ToUpperInvariant());

    public static string Normalize(string? code)
    {
        var normalized = code?.Trim().ToUpperInvariant() ?? "";
        if (!Known.ContainsKey(normalized))
        {
            throw new DomainException("unknown_currency", $"Unknown currency '{code}'.");
        }

        return normalized;
    }

    public static int DecimalPlaces(string code) => Known[code].Decimals;

    public static string Name(string code) => Known[code].Name;
}
