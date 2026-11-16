using System.Globalization;
using Waypoint.Domain.Benefits;
using Waypoint.Domain.Expenses;
using Waypoint.Domain.Integrations;
using Waypoint.Domain.TimeOff;

namespace Waypoint.Web.Components.Pages.Manage;

/// <summary>Display helpers for the Manage pages: day counts and the badge tone of each status (text + colour, never colour alone).</summary>
public static class ManageUi
{
    public static string Days(decimal days) => days.ToString("0.#", CultureInfo.InvariantCulture) + (days == 1m ? " day" : " days");

    public static string Number(decimal value) => value.ToString("0.#", CultureInfo.InvariantCulture);

    public static string Rate(decimal rate) => rate.ToString("0.########", CultureInfo.InvariantCulture);

    public static string Amount(decimal? amount) => amount?.ToString("0.####", CultureInfo.InvariantCulture) ?? "";

    public static string Month(int month) => CultureInfo.InvariantCulture.DateTimeFormat.GetAbbreviatedMonthName(month);

    public static string Range(DateOnly start, DateOnly end, bool startsAtMidday = false, bool endsAtMidday = false)
    {
        var text = start == end ? Fmt.Date(start) : $"{start.ToString("d MMM", CultureInfo.InvariantCulture)} – {Fmt.Date(end)}";
        return (start == end, startsAtMidday, endsAtMidday) switch
        {
            (true, true, _) => text + " (afternoon)",
            (true, _, true) => text + " (morning)",
            (false, true, true) => text + " (from midday, until midday)",
            (false, true, false) => text + " (from midday)",
            (false, false, true) => text + " (until midday)",
            _ => text,
        };
    }

    public static string Tone(LeaveRequestStatus status) => status switch
    {
        LeaveRequestStatus.Approved => "success",
        LeaveRequestStatus.Rejected => "danger",
        LeaveRequestStatus.Cancelled => "neutral",
        _ => "warning",
    };

    public static string Tone(ExpenseClaimStatus status) => status switch
    {
        ExpenseClaimStatus.Approved => "info",
        ExpenseClaimStatus.Reimbursed => "success",
        ExpenseClaimStatus.Rejected => "danger",
        ExpenseClaimStatus.Withdrawn => "neutral",
        _ => "warning",
    };

    public static string Label(ExpenseClaimStatus status) => status switch
    {
        ExpenseClaimStatus.Submitted => "Awaiting review",
        ExpenseClaimStatus.Approved => "Approved · in next payroll",
        _ => status.ToString(),
    };

    public static string Tone(EnrollmentStatus status) => status == EnrollmentStatus.Enrolled ? "success" : "neutral";

    public static string Tone(WebhookSubscriptionStatus status) => status switch
    {
        WebhookSubscriptionStatus.Active => "success",
        WebhookSubscriptionStatus.Disabled => "danger",
        _ => "neutral",
    };

    public static string Tone(WebhookDeliveryStatus status) => status switch
    {
        WebhookDeliveryStatus.Delivered => "success",
        WebhookDeliveryStatus.Failed => "danger",
        _ => "warning",
    };

    public static string Window(DateOnly? opens, DateOnly? closes) =>
        opens is { } o && closes is { } c ? $"{o.ToString("d MMM", CultureInfo.InvariantCulture)} – {Fmt.Date(c)}" : "Open all year";

    /// <summary>One-letter code for a calendar cell, so the grid is readable without relying on colour.</summary>
    public static string Letter(LeaveType type) => type switch
    {
        LeaveType.Annual => "A",
        LeaveType.Sick => "S",
        LeaveType.Parental => "P",
        _ => "U",
    };
}
