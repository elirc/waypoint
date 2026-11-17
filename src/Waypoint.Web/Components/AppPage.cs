using System.Globalization;
using Microsoft.AspNetCore.Components;
using Microsoft.EntityFrameworkCore;
using Waypoint.Application.Abstractions;
using Waypoint.Application.Common;
using Waypoint.Domain.Common;
using Waypoint.Domain.Countries;
using Waypoint.Web.Infrastructure;

namespace Waypoint.Web.Components;

/// <summary>
/// Base class for every page (<c>@inherits AppPage</c>). Pages are static server-rendered:
/// GET → <see cref="LoadAsync"/> in OnInitializedAsync; POST → a named form handler that calls <see cref="SubmitAsync"/>
/// and then <see cref="RedirectWithFlash"/> (Post/Redirect/Get). Remember OnInitializedAsync ALSO runs before a POST handler.
/// </summary>
public abstract class AppPage : ComponentBase
{
    private static readonly IReadOnlyDictionary<string, string[]> NoErrors = new Dictionary<string, string[]>();

    [Inject]
    protected NavigationManager Nav { get; set; } = null!;

    [Inject]
    protected ICurrentUser CurrentUser { get; set; } = null!;

    [Inject]
    protected Flash Flash { get; set; } = null!;

    [CascadingParameter]
    protected HttpContext? HttpContext { get; set; }

    /// <summary>Banner message for the last failed submit.</summary>
    protected string? Error { get; set; }

    /// <summary>Per-field messages for the last failed submit, keyed by camelCase command property.</summary>
    protected IReadOnlyDictionary<string, string[]> FieldErrors { get; private set; } = NoErrors;

    protected CancellationToken Ct => HttpContext?.RequestAborted ?? CancellationToken.None;

    /// <summary>Runs a query for page load. Unknown/foreign ids render the 404 page; missing permission goes to /forbidden.</summary>
    protected async Task<bool> LoadAsync(Func<Task> load)
    {
        try
        {
            await load();
            return true;
        }
        catch (NotFoundException)
        {
            Nav.NotFound();
            return false;
        }
        catch (ForbiddenException)
        {
            Nav.NavigateTo("/forbidden");
            return false;
        }
    }

    /// <summary>Runs a command from a form post. Returns false (with <see cref="Error"/>/<see cref="FieldErrors"/> set) on any expected failure.</summary>
    protected async Task<bool> SubmitAsync(Func<Task> action)
    {
        Error = null;
        FieldErrors = NoErrors;
        try
        {
            await action();
            return true;
        }
        catch (ValidationException ex)
        {
            FieldErrors = ex.Errors;
            Error = ex.Message;
        }
        catch (AppException ex)
        {
            Error = ex.Message;
        }
        catch (DomainException ex)
        {
            Error = ex.Message;
        }
        catch (DbUpdateConcurrencyException)
        {
            Error = "Someone else changed this record while you were editing. Reload the page and try again.";
        }
        catch (DbUpdateException ex) when (DatabaseRaces.IsLostRace(ex))
        {
            Error = DatabaseRaces.Message;
        }

        return false;
    }

    protected void RedirectWithFlash(string url, string message)
    {
        Flash.Set(message);
        Nav.NavigateTo(url);
    }
}

/// <summary>Display formatting used across pages. Invariant culture: the UI is English and numbers must not flip with server locale.</summary>
public static class Fmt
{
    public static string Money(Money money) => money.Currency is null ? "—" : money.ToString();

    public static string Date(DateOnly date) => date.ToString("d MMM yyyy", CultureInfo.InvariantCulture);

    public static string Date(DateOnly? date) => date is { } d ? Date(d) : "—";

    public static string Date(DateTimeOffset moment) => moment.UtcDateTime.ToString("d MMM yyyy", CultureInfo.InvariantCulture);

    public static string DateTime(DateTimeOffset moment) => moment.UtcDateTime.ToString("d MMM yyyy HH:mm 'UTC'", CultureInfo.InvariantCulture);

    public static string DateTime(DateTimeOffset? moment) => moment is { } m ? DateTime(m) : "—";

    /// <summary>Value for an <c>&lt;input type="date"&gt;</c>.</summary>
    public static string IsoDate(DateOnly? date) => date?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) ?? "";

    public static string Percent(decimal fraction) => (fraction * 100m).ToString("0.##", CultureInfo.InvariantCulture) + "%";

    public static string Country(string? code) => CountryCatalog.Find(code)?.Name ?? code ?? "—";

    /// <summary>"HrManager" → "HR manager", "AwaitingSignature" → "Awaiting signature".</summary>
    public static string Label(Enum value)
    {
        var text = value.ToString();
        var words = System.Text.RegularExpressions.Regex.Replace(text, "(?<=[a-z])(?=[A-Z])", " ");
        var label = char.ToUpperInvariant(words[0]) + words[1..].ToLowerInvariant();
        return label.Replace("Hr ", "HR ", StringComparison.Ordinal).Replace("Eor ", "EOR ", StringComparison.Ordinal);
    }

    /// <summary>Badge colour for a status-like enum, by naming convention. Unknown names are neutral.</summary>
    public static string Tone(Enum value) => value.ToString() switch
    {
        "Active" or "Approved" or "Paid" or "Signed" or "Completed" or "Verified" or "Succeeded" or "Enrolled" or "Delivered" => "success",
        "Draft" or "Ended" or "Cancelled" or "Canceled" or "Withdrawn" or "Void" or "Voided" or "Archived" or "Expired" or "Revoked" => "neutral",
        "Rejected" or "Failed" or "Overdue" or "Terminated" or "Declined" => "danger",
        _ => "warning",
    };
}
