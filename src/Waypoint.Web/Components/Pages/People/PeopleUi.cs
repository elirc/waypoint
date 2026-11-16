using System.Globalization;
using Waypoint.Domain.Common;
using Waypoint.Domain.People;
using Waypoint.Domain.Workforce;

namespace Waypoint.Web.Components.Pages.People;

/// <summary>
/// Presentation helpers shared by the People pages. Form inputs arrive as strings and are parsed HERE with the
/// invariant culture ("86,000.50" always means eighty-six thousand), then validated in the use case — a value that
/// does not parse becomes null and the use case reports the field as missing or invalid.
/// </summary>
public static class PeopleUi
{
    public static decimal? Decimal(string? text) =>
        decimal.TryParse(text?.Trim(), NumberStyles.Number, CultureInfo.InvariantCulture, out var value) ? value : null;

    public static int? Int(string? text) =>
        int.TryParse(text?.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) ? value : null;

    public static DateOnly? Date(string? text) =>
        DateOnly.TryParseExact(text?.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var value) ? value : null;

    public static Guid? Id(string? text) => Guid.TryParse(text, out var value) ? value : null;

    public static T? Enum<T>(string? text)
        where T : struct, Enum =>
        System.Enum.TryParse<T>(text, ignoreCase: true, out var value) && System.Enum.IsDefined(value) ? value : null;

    /// <summary>Plain number for an input's value attribute: no thousands separators, no trailing zeros beyond the currency's decimals.</summary>
    public static string Number(decimal? value) => value?.ToString("0.####", CultureInfo.InvariantCulture) ?? "";

    public static string Per(PayBasis basis) => basis switch
    {
        PayBasis.Annual => "per year",
        PayBasis.Monthly => "per month",
        _ => "per hour",
    };

    public static string Pay(Money amount, PayBasis basis) => $"{Fmt.Money(amount)} {Per(basis)}";

    public static string TypeLabel(WorkerType type) => type == WorkerType.EorEmployee ? "EOR employee" : "Contractor";

    public static string Label(ComplianceStatus status) => status switch
    {
        ComplianceStatus.PendingReview => "In review",
        ComplianceStatus.ExpiringSoon => "Expiring soon",
        _ => status.ToString(),
    };

    public static string Tone(ComplianceStatus status) => status switch
    {
        ComplianceStatus.Valid => "success",
        ComplianceStatus.Waived => "neutral",
        ComplianceStatus.PendingReview => "info",
        ComplianceStatus.ExpiringSoon => "warning",
        ComplianceStatus.Missing => "warning",
        _ => "danger",
    };

    public static string Tone(DocumentStatus status) => status switch
    {
        DocumentStatus.Approved => "success",
        DocumentStatus.Rejected => "danger",
        DocumentStatus.PendingReview => "info",
        _ => "neutral",
    };

    public static string Tone(QuoteStatus status) => status switch
    {
        QuoteStatus.Converted => "success",
        QuoteStatus.Archived => "neutral",
        _ => "info",
    };

    public static string Tone(CompensationChangeStatus status) => status switch
    {
        CompensationChangeStatus.Applied => "success",
        CompensationChangeStatus.Cancelled => "neutral",
        _ => "warning",
    };

    public static string ContractKindLabel(ContractKind kind) => kind == ContractKind.Employment ? "Employment agreement" : "Contractor agreement";

    public static string DaysLeft(int? days) => days switch
    {
        null => "",
        < 0 => $"{-days} days ago",
        0 => "today",
        1 => "in 1 day",
        _ => $"in {days} days",
    };

    /// <summary>First 12 characters of a SHA-256 hex digest — enough for a human to compare two rows.</summary>
    public static string ShortHash(string hash) => hash.Length > 12 ? hash[..12] + "…" : hash;

    /// <summary>The caller's address as the server saw it (after forwarded-header processing).</summary>
    public static string? ClientIp(HttpContext? context) => context?.Connection.RemoteIpAddress?.ToString();

    public static string? UserAgent(HttpContext? context) => context?.Request.Headers.UserAgent.ToString();
}
