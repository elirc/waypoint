using System.Globalization;
using System.Text;
using Waypoint.Application.Abstractions;
using Waypoint.Domain.Identity;
using Waypoint.Domain.Workforce;

namespace Waypoint.Application.Reporting;

/// <summary>Small helpers shared by the Manage features (time off, expenses, benefits, reporting).</summary>
public static class ManageClock
{
    /// <summary>"Today" for business rules is the UTC calendar date. One definition, so two use cases can never disagree at midnight.</summary>
    public static DateOnly Today(this TimeProvider clock) => DateOnly.FromDateTime(clock.GetUtcNow().UtcDateTime);
}

/// <summary>
/// The people-manager rule in one place: a <see cref="OrgRole.PeopleManager"/> sees and decides only for their direct
/// reports; HR, finance and admins see the whole organization. Queries start from <see cref="VisibleWorkers"/> so the
/// rule is part of the SQL, not a filter someone has to remember to apply afterwards.
/// </summary>
public static class ManagerScope
{
    public static IQueryable<Worker> VisibleWorkers(IAppDb db, ICurrentUser user)
    {
        var workers = db.Set<Worker>().AsQueryable();
        if (user.Role != OrgRole.PeopleManager)
        {
            return workers;
        }

        // A people manager without a worker record manages nobody (Guid.Empty matches no row).
        var me = user.WorkerId ?? Guid.Empty;
        return workers.Where(w => w.ManagerWorkerId == me);
    }

    public static bool Covers(ICurrentUser user, Worker worker) =>
        user.Role != OrgRole.PeopleManager || (user.WorkerId is { } me && worker.ManagerWorkerId == me);
}

/// <summary>
/// Minimal RFC 4180 CSV writer that is safe to open in a spreadsheet.
/// A cell that starts with <c>= + - @</c> (or a tab / carriage return) would be run as a FORMULA by Excel and
/// Google Sheets — "CSV injection". Any text cell that starts that way is prefixed with an apostrophe so it stays text.
/// Numbers are passed through <see cref="Number"/> and are exempt (a negative amount legitimately starts with '-').
/// </summary>
public sealed class CsvWriter
{
    private readonly StringBuilder _builder = new();

    public CsvWriter(params string[] header) => Row(header.Cast<object?>().ToArray());

    public int RowCount { get; private set; } = -1;

    /// <summary>Marks a value as numeric so the formula guard leaves it alone.</summary>
    /// <remarks>Trailing zeros are dropped ("80.2500" from a numeric(19,4) column becomes "80.25"): the value is the same and the file is easier to read.</remarks>
    public static object Number(decimal value) => new RawCell(value.ToString("0.############################", CultureInfo.InvariantCulture));

    public static object Number(int value) => new RawCell(value.ToString(CultureInfo.InvariantCulture));

    public CsvWriter Row(params object?[] cells)
    {
        for (var i = 0; i < cells.Length; i++)
        {
            if (i > 0)
            {
                _builder.Append(',');
            }

            _builder.Append(cells[i] switch
            {
                null => "",
                RawCell raw => raw.Text,
                DateOnly date => date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                DateTimeOffset moment => moment.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture),
                Guid id => id.ToString(),
                var other => Escape(Convert.ToString(other, CultureInfo.InvariantCulture) ?? ""),
            });
        }

        _builder.Append("\r\n");
        RowCount++;
        return this;
    }

    public static string Escape(string value)
    {
        var text = value;
        if (text.Length > 0 && text[0] is '=' or '+' or '-' or '@' or '\t' or '\r')
        {
            text = "'" + text;
        }

        return text.AsSpan().IndexOfAny(",\"\r\n") >= 0 ? "\"" + text.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"" : text;
    }

    public override string ToString() => _builder.ToString();

    private sealed record RawCell(string Text);
}

/// <summary>A generated file handed to the web layer.</summary>
public sealed record CsvExport(string FileName, string Content, bool Truncated = false);
