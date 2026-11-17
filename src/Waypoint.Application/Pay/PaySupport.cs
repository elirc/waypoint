using System.Data.Common;
using System.Globalization;
using System.Linq.Expressions;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Waypoint.Application.Abstractions;
using Waypoint.Application.Common;
using Waypoint.Domain.Common;
using Waypoint.Domain.Pay;
using Waypoint.Domain.Workforce;

namespace Waypoint.Application.Pay;

// ─────────────────────────────────────────────────────────────────────────────
// Ports owned by the Pay module (implemented in Waypoint.Infrastructure/Pay).
// ─────────────────────────────────────────────────────────────────────────────

/// <summary>What we ask the payout provider to do. <see cref="IdempotencyKey"/> identifies the payment for ever: the same key must never move money twice.</summary>
public sealed record PaymentInstruction(string IdempotencyKey, Money Amount, string BeneficiaryName, string BeneficiaryCountry, string Description);

/// <summary>A definite answer from the provider. "I do not know" (timeout, 5xx) is not a result — it is an exception, and the caller retries with the same key.</summary>
public sealed record PaymentResult(bool Succeeded, string? ProviderReference, string? FailureCode, string? FailureMessage)
{
    public static PaymentResult Success(string providerReference) => new(true, providerReference, null, null);

    public static PaymentResult Declined(string code, string message) => new(false, null, code, message);
}

/// <summary>The payout provider (bank / payment rail). Called only from the payment processor, never from a request thread.</summary>
public interface IPaymentGateway
{
    Task<PaymentResult> SendAsync(PaymentInstruction instruction, CancellationToken ct);
}

/// <summary>
/// Hands out the next number of a document series for the current organization.
/// MUST be called inside the transaction that inserts the document: the number is only "used" if that transaction
/// commits, and concurrent callers wait for each other, so the sequence has no gaps and no duplicates.
/// </summary>
public interface IInvoiceNumberAllocator
{
    Task<long> NextAsync(string series, CancellationToken ct);
}

/// <summary>An uploaded file as the application layer sees it (no ASP.NET types).</summary>
public sealed record FileUpload(Stream Content, string FileName, string ContentType);

// ─────────────────────────────────────────────────────────────────────────────
// Small helpers shared by the Pay use cases.
// ─────────────────────────────────────────────────────────────────────────────

public static class PayClock
{
    /// <summary>The current UTC calendar date. Payroll cut-offs and due dates are compared against this.</summary>
    public static DateOnly Today(this TimeProvider clock) => DateOnly.FromDateTime(clock.GetUtcNow().UtcDateTime);
}

public static class PayText
{
    /// <summary>"5 Nov 2026" — culture-invariant, for notifications and audit summaries.</summary>
    public static string Date(DateOnly date) => date.ToString("d MMM yyyy", CultureInfo.InvariantCulture);

    public static string IsoDate(DateOnly date) => date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    /// <summary>An amount as a person would type it into a form field: "4800.00", "150000" for JPY. No separators, no currency.</summary>
    public static string Amount(Money money) => money.Rounded().Amount.ToString("F" + Currencies.DecimalPlaces(money.Currency), CultureInfo.InvariantCulture);
}

internal static class PayDb
{
    /// <summary>
    /// "The database refused because someone else got there first", read through the provider-neutral
    /// <see cref="DbException.SqlState"/>: 23505 unique_violation, 40P01 deadlock_detected, 40001 serialization_failure.
    /// </summary>
    public static bool IsLostRace(DbUpdateException exception) =>
        exception is not DbUpdateConcurrencyException && exception.InnerException is DbException { SqlState: "23505" or "40P01" or "40001" };

    /// <summary>
    /// Saves, translating a lost race into a 409. The unique index is the real guard against two requests doing
    /// the same thing at once; the friendly pre-check in the use case only covers the common, sequential case.
    /// </summary>
    public static async Task SaveOrConflictAsync(this IAppDb db, string conflictMessage, CancellationToken ct)
    {
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException ex) when (IsLostRace(ex))
        {
            throw new ConflictException(conflictMessage);
        }
    }

    /// <summary>Optimistic check for "act on what I looked at": the caller sends the version it rendered.</summary>
    public static void EnsureVersion(uint actual, uint? expected, string what)
    {
        if (expected is { } version && version != actual)
        {
            throw new ConflictException($"{what} changed since you opened it. Reload the page and review it again.");
        }
    }
}

public static class PayrollEligibility
{
    /// <summary>
    /// The SQL-translatable twin of <see cref="Worker.IsEngagedDuring"/> for EOR employees of one country.
    /// The domain method stays the rule of record: callers re-check loaded workers with it (and a unit test
    /// compiles this expression and compares the two on edge cases).
    /// </summary>
    public static Expression<Func<Worker, bool>> EmployeesOn(string countryCode, DateOnly periodStart, DateOnly periodEnd) =>
        w => w.Type == WorkerType.EorEmployee
            && w.CountryCode == countryCode
            && (w.Status == WorkerStatus.Active || w.Status == WorkerStatus.Offboarding || w.Status == WorkerStatus.Ended)
            && w.StartDate != null && w.StartDate <= periodEnd
            && (w.EndDate == null || w.EndDate >= periodStart);

    public static Expression<Func<Worker, bool>> EmployeesEngaged(DateOnly periodStart, DateOnly periodEnd) =>
        w => w.Type == WorkerType.EorEmployee
            && (w.Status == WorkerStatus.Active || w.Status == WorkerStatus.Offboarding || w.Status == WorkerStatus.Ended)
            && w.StartDate != null && w.StartDate <= periodEnd
            && (w.EndDate == null || w.EndDate >= periodStart);
}

/// <summary>Parsing of user-typed numbers. Invariant culture: "1,234.50" and "1234.5" are accepted, "1.234,50" is not guessed at.</summary>
public static class PayParsing
{
    public static decimal? Amount(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        return decimal.TryParse(text.Trim(), NumberStyles.Number, CultureInfo.InvariantCulture, out var value) ? value : null;
    }

    /// <summary>True if <paramref name="amount"/> has no more decimals than <paramref name="currency"/> allows (0 for JPY).</summary>
    public static bool FitsCurrency(decimal amount, string currency) =>
        Currencies.IsKnown(currency) && new Money(amount, currency).Rounded().Amount == amount;
}

/// <summary>
/// CSV writing that is safe to open in a spreadsheet. A cell beginning with = + - @ (or tab / carriage return) is
/// treated as a FORMULA by Excel and Sheets — "=HYPERLINK(...)" in a department name would run on the accountant's
/// machine. Such text cells are prefixed with an apostrophe, which spreadsheets show as plain text.
/// </summary>
public static class Csv
{
    private static readonly char[] FormulaTriggers = ['=', '+', '-', '@', '\t', '\r'];

    public static string Text(string? value)
    {
        var text = value ?? "";
        if (text.Length > 0 && FormulaTriggers.Contains(text[0]))
        {
            text = "'" + text;
        }

        return Quote(text);
    }

    /// <summary>Numbers are written by us, never copied from user input, so they are emitted bare (and invariant, without trailing zeros).</summary>
    public static string Number(decimal value) => value.ToString("0.############", CultureInfo.InvariantCulture);

    /// <summary>An amount with exactly the currency's decimals and no thousands separator: "1234.50", "150000" for JPY.</summary>
    public static string Amount(Money money) => money.Rounded().Amount.ToString("F" + Currencies.DecimalPlaces(money.Currency), CultureInfo.InvariantCulture);

    public static string Number(int value) => value.ToString(CultureInfo.InvariantCulture);

    public static string Line(params string[] cells) => string.Join(',', cells) + "\r\n";

    public static StringBuilder AppendCsvLine(this StringBuilder builder, params string[] cells) => builder.Append(Line(cells));

    private static string Quote(string text) =>
        text.IndexOfAny([',', '"', '\n', '\r']) >= 0 || text.StartsWith(' ') || text.EndsWith(' ')
            ? "\"" + text.Replace("\"", "\"\"", StringComparison.Ordinal) + "\""
            : text;
}
