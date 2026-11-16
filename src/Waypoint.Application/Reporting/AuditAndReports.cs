using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Waypoint.Application.Abstractions;
using Waypoint.Application.Common;
using Waypoint.Domain.Benefits;
using Waypoint.Domain.Expenses;
using Waypoint.Domain.Identity;
using Waypoint.Domain.Integrations;
using Waypoint.Domain.Platform;
using Waypoint.Domain.TimeOff;
using Waypoint.Domain.Workforce;

namespace Waypoint.Application.Reporting;

// ── Audit log viewer ────────────────────────────────────────────────────────

/// <param name="Actor">Part of the actor's name (case-insensitive).</param>
/// <param name="Action">An action or a prefix of one: <c>leave_request</c> matches <c>leave_request.approved</c>.</param>
public sealed record AuditLogFilter(string? Actor = null, string? Action = null, string? EntityType = null, Guid? EntityId = null, DateOnly? From = null, DateOnly? To = null);

public sealed record AuditEntryDto(Guid Id, DateTimeOffset OccurredAt, string ActorName, string Action, string EntityType, Guid EntityId, string Summary, string? DataJson);

/// <summary>
/// Read-only by design: there is no use case that edits or deletes an audit entry, and the entity has no method that
/// could. An audit trail that its subjects can rewrite proves nothing.
/// </summary>
public sealed class SearchAuditLog(IAppDb db, ICurrentUser currentUser) : IUseCase
{
    public const int ExportLimit = 5000;

    public async Task<PagedResult<AuditEntryDto>> Handle(AuditLogFilter filter, PageRequest page, CancellationToken ct)
    {
        currentUser.Require(Permissions.AuditRead);
        return await Project(Filtered(filter)).ToPagedAsync(page, ct);
    }

    /// <summary>The newest <see cref="ExportLimit"/> matching entries as CSV. Bounded so one click cannot read the whole table into memory.</summary>
    public async Task<CsvExport> ExportAsync(AuditLogFilter filter, CancellationToken ct)
    {
        currentUser.Require(Permissions.AuditRead);
        var rows = await Project(Filtered(filter)).Take(ExportLimit + 1).ToListAsync(ct);
        var csv = new CsvWriter("occurred_at", "actor", "action", "entity_type", "entity_id", "summary", "data");
        foreach (var row in rows.Take(ExportLimit))
        {
            csv.Row(row.OccurredAt, row.ActorName, row.Action, row.EntityType, row.EntityId, row.Summary, row.DataJson);
        }

        return new CsvExport("audit-log.csv", csv.ToString(), rows.Count > ExportLimit);
    }

    private IQueryable<AuditEntry> Filtered(AuditLogFilter filter)
    {
        var query = db.Set<AuditEntry>().AsQueryable();
        if (!string.IsNullOrWhiteSpace(filter.Actor))
        {
            var actor = filter.Actor.Trim().ToLowerInvariant();
            query = query.Where(a => a.ActorName.ToLower().Contains(actor));
        }

        if (!string.IsNullOrWhiteSpace(filter.Action))
        {
            var action = filter.Action.Trim().ToLowerInvariant();
            query = query.Where(a => a.Action.StartsWith(action));
        }

        if (!string.IsNullOrWhiteSpace(filter.EntityType))
        {
            var entityType = filter.EntityType.Trim().ToLowerInvariant();
            query = query.Where(a => a.EntityType.ToLower() == entityType);
        }

        if (filter.EntityId is { } entityId)
        {
            query = query.Where(a => a.EntityId == entityId);
        }

        if (filter.From is { } from)
        {
            var start = new DateTimeOffset(from.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
            query = query.Where(a => a.OccurredAt >= start);
        }

        if (filter.To is { } to)
        {
            // Inclusive end date: everything before the start of the following day.
            var end = new DateTimeOffset(to.AddDays(1).ToDateTime(TimeOnly.MinValue), TimeSpan.Zero);
            query = query.Where(a => a.OccurredAt < end);
        }

        return query.OrderByDescending(a => a.OccurredAt).ThenBy(a => a.Id);
    }

    private static IQueryable<AuditEntryDto> Project(IQueryable<AuditEntry> entries) =>
        entries.Select(a => new AuditEntryDto(a.Id, a.OccurredAt, a.ActorName, a.Action, a.EntityType, a.EntityId, a.Summary, a.DataJson));
}

// ── Reports hub ─────────────────────────────────────────────────────────────

public sealed record HeadcountCellDto(DateOnly AsOf, string CountryCode, WorkerType Type, int Count);

public sealed record BreakdownDto(string Key, int Count);

/// <param name="Trend">Headcount on the last day of each of the past twelve months (today for the current month), by country and type.</param>
public sealed record HeadcountReportDto(IReadOnlyList<DateOnly> Months, IReadOnlyList<HeadcountCellDto> Trend, IReadOnlyList<BreakdownDto> ByCountry, IReadOnlyList<BreakdownDto> ByType, IReadOnlyList<BreakdownDto> ByStatus)
{
    public int On(DateOnly asOf, WorkerType? type = null) => Trend.Where(c => c.AsOf == asOf && (type is null || c.Type == type)).Sum(c => c.Count);
}

public sealed record TimeOffUsageCellDto(LeaveType Type, int Month, decimal Days);

public sealed record TimeOffReportDto(int Year, IReadOnlyList<TimeOffUsageCellDto> Cells)
{
    public decimal Days(LeaveType type, int? month = null) => Cells.Where(c => c.Type == type && (month is null || c.Month == month)).Sum(c => c.Days);
}

public sealed record ExpenseTotalDto(int Month, ExpenseCategory Category, string Currency, decimal Total, int Claims);

public sealed record ExpenseReportDto(int Year, IReadOnlyList<ExpenseTotalDto> Rows);

/// <summary>
/// The three Manage reports. Each is an aggregate computed by the database (GROUP BY), never a list of rows summed
/// in memory, and each has a CSV twin built from the same query so the screen and the export cannot disagree.
/// </summary>
public sealed class Reports(IAppDb db, ICurrentUser currentUser, TimeProvider clock) : IUseCase
{
    public async Task<HeadcountReportDto> HeadcountAsync(CancellationToken ct)
    {
        currentUser.Require(Permissions.ReportsRead);
        var today = clock.Today();
        var months = Enumerable.Range(0, 12)
            .Select(back => new DateOnly(today.Year, today.Month, 1).AddMonths(1 - back).AddDays(-1)) // last day of each month
            .Select(monthEnd => monthEnd > today ? today : monthEnd)
            .Reverse().ToList();

        var trend = new List<HeadcountCellDto>();
        foreach (var asOf in months)
        {
            // "Engaged on that day": started on or before it and not ended before it. One grouped query per month.
            var cells = await db.Set<Worker>()
                .Where(w => (w.Status == WorkerStatus.Active || w.Status == WorkerStatus.Offboarding || w.Status == WorkerStatus.Ended)
                    && w.StartDate != null && w.StartDate <= asOf && (w.EndDate == null || w.EndDate >= asOf))
                .GroupBy(w => new { w.CountryCode, w.Type })
                .Select(g => new { g.Key.CountryCode, g.Key.Type, Count = g.Count() })
                .ToListAsync(ct);
            trend.AddRange(cells.Select(c => new HeadcountCellDto(asOf, c.CountryCode, c.Type, c.Count)));
        }

        var current = trend.Where(c => c.AsOf == today).ToList();
        var byStatus = await db.Set<Worker>().GroupBy(w => w.Status).Select(g => new { Status = g.Key, Count = g.Count() }).ToListAsync(ct);
        return new HeadcountReportDto(
            months,
            trend,
            current.GroupBy(c => c.CountryCode).Select(g => new BreakdownDto(g.Key, g.Sum(c => c.Count))).OrderByDescending(b => b.Count).ThenBy(b => b.Key, StringComparer.Ordinal).ToList(),
            current.GroupBy(c => c.Type).Select(g => new BreakdownDto(g.Key.ToString(), g.Sum(c => c.Count))).OrderBy(b => b.Key, StringComparer.Ordinal).ToList(),
            byStatus.OrderBy(s => s.Status).Select(s => new BreakdownDto(s.Status.ToString(), s.Count)).ToList());
    }

    public async Task<CsvExport> HeadcountCsvAsync(CancellationToken ct)
    {
        var report = await HeadcountAsync(ct);
        var csv = new CsvWriter("as_of", "country", "worker_type", "headcount");
        foreach (var cell in report.Trend.OrderBy(c => c.AsOf).ThenBy(c => c.CountryCode, StringComparer.Ordinal).ThenBy(c => c.Type))
        {
            csv.Row(cell.AsOf, cell.CountryCode, cell.Type.ToString(), CsvWriter.Number(cell.Count));
        }

        return new CsvExport("headcount.csv", csv.ToString());
    }

    /// <summary>Approved leave days by type and month, from the per-day rows (so a request that crosses a month end is split correctly).</summary>
    public async Task<TimeOffReportDto> TimeOffAsync(int? year, CancellationToken ct)
    {
        currentUser.Require(Permissions.ReportsRead);
        var reportYear = NormalizeYear(year);
        var (start, end) = (new DateOnly(reportYear, 1, 1), new DateOnly(reportYear, 12, 31));
        var cells = await (
            from day in db.Set<LeaveDay>()
            join request in db.Set<LeaveRequest>() on day.RequestId equals request.Id
            where request.Status == LeaveRequestStatus.Approved && day.Date >= start && day.Date <= end
            group day by new { day.Type, day.Date.Month } into g
            select new { g.Key.Type, g.Key.Month, Days = g.Sum(d => d.Fraction) }).ToListAsync(ct);
        return new TimeOffReportDto(reportYear, cells.Select(c => new TimeOffUsageCellDto(c.Type, c.Month, c.Days)).OrderBy(c => c.Type).ThenBy(c => c.Month).ToList());
    }

    public async Task<CsvExport> TimeOffCsvAsync(int? year, CancellationToken ct)
    {
        var report = await TimeOffAsync(year, ct);
        var csv = new CsvWriter("year", "month", "leave_type", "days");
        foreach (var cell in report.Cells.OrderBy(c => c.Month).ThenBy(c => c.Type))
        {
            csv.Row(CsvWriter.Number(report.Year), CsvWriter.Number(cell.Month), cell.Type.ToString(), CsvWriter.Number(cell.Days));
        }

        return new CsvExport(string.Create(CultureInfo.InvariantCulture, $"time-off-{report.Year}.csv"), csv.ToString());
    }

    /// <summary>
    /// Approved and reimbursed claims by month, category and ORIGINAL currency. Totals are never added across
    /// currencies: a single "total" would need an FX rate per row, and inventing one would make the report wrong.
    /// </summary>
    public async Task<ExpenseReportDto> ExpensesAsync(int? year, CancellationToken ct)
    {
        currentUser.Require(Permissions.ReportsRead);
        var reportYear = NormalizeYear(year);
        var (start, end) = (new DateOnly(reportYear, 1, 1), new DateOnly(reportYear, 12, 31));
        var rows = await db.Set<ExpenseClaim>()
            .Where(c => (c.Status == ExpenseClaimStatus.Approved || c.Status == ExpenseClaimStatus.Reimbursed) && c.ExpenseDate >= start && c.ExpenseDate <= end)
            .GroupBy(c => new { c.ExpenseDate.Month, c.Category, c.Amount.Currency })
            .Select(g => new { g.Key.Month, g.Key.Category, g.Key.Currency, Total = g.Sum(c => c.Amount.Amount), Claims = g.Count() })
            .ToListAsync(ct);
        return new ExpenseReportDto(reportYear, rows.Select(r => new ExpenseTotalDto(r.Month, r.Category, r.Currency, new Domain.Common.Money(r.Total, r.Currency).Rounded().Amount, r.Claims))
            .OrderBy(r => r.Month).ThenBy(r => r.Category).ThenBy(r => r.Currency, StringComparer.Ordinal).ToList());
    }

    public async Task<CsvExport> ExpensesCsvAsync(int? year, CancellationToken ct)
    {
        var report = await ExpensesAsync(year, ct);
        var csv = new CsvWriter("year", "month", "category", "currency", "total", "claims");
        foreach (var row in report.Rows)
        {
            csv.Row(CsvWriter.Number(report.Year), CsvWriter.Number(row.Month), row.Category.ToString(), row.Currency, CsvWriter.Number(row.Total), CsvWriter.Number(row.Claims));
        }

        return new CsvExport(string.Create(CultureInfo.InvariantCulture, $"expenses-{report.Year}.csv"), csv.ToString());
    }

    private int NormalizeYear(int? year) => year is >= 2000 and <= 2100 ? year.Value : clock.Today().Year;
}

// ── Dashboards ──────────────────────────────────────────────────────────────

/// <summary>The Manage module's numbers and to-dos on /dashboard and /me. Each block is guarded by the permission that guards the page it links to.</summary>
public sealed class ManageDashboard(IAppDb db, ICurrentUser currentUser, TimeOff.LeaveBalances balances, TimeProvider clock) : IDashboardContributor
{
    public Task<DashboardContribution> GetAsync(DashboardAudience audience, CancellationToken ct) =>
        !currentUser.IsAuthenticated ? Task.FromResult(DashboardContribution.Empty)
        : audience == DashboardAudience.Organization ? OrganizationAsync(ct)
        : WorkerAsync(ct);

    private async Task<DashboardContribution> OrganizationAsync(CancellationToken ct)
    {
        var stats = new List<DashboardStat>();
        var actions = new List<DashboardAction>();
        var today = clock.Today();

        if (currentUser.Can(Permissions.TimeOffApprove))
        {
            var visible = ManagerScope.VisibleWorkers(db, currentUser);
            var pending = await db.Set<LeaveRequest>().CountAsync(r => r.Status == LeaveRequestStatus.Pending && visible.Any(w => w.Id == r.WorkerId), ct);
            var away = await db.Set<LeaveRequest>().CountAsync(r => r.Status == LeaveRequestStatus.Approved && r.StartDate <= today && r.EndDate >= today && visible.Any(w => w.Id == r.WorkerId), ct);
            stats.Add(new DashboardStat("On leave today", away.ToString(CultureInfo.InvariantCulture), null, "/time-off?tab=calendar", 300));
            actions.Add(new DashboardAction("Leave requests to approve", "/time-off", pending, 300));
        }

        if (currentUser.Can(Permissions.ExpensesApprove))
        {
            var visible = ManagerScope.VisibleWorkers(db, currentUser);
            var submitted = await db.Set<ExpenseClaim>().CountAsync(c => c.Status == ExpenseClaimStatus.Submitted && visible.Any(w => w.Id == c.WorkerId), ct);
            stats.Add(new DashboardStat("Expense claims to review", submitted.ToString(CultureInfo.InvariantCulture), null, "/expenses", 310));
            actions.Add(new DashboardAction("Expense claims to review", "/expenses", submitted, 310));
        }

        if (currentUser.Can(Permissions.BenefitsManage))
        {
            var enrolled = await db.Set<BenefitEnrollment>().CountAsync(e => e.Status == EnrollmentStatus.Enrolled, ct);
            stats.Add(new DashboardStat("Benefit enrollments", enrolled.ToString(CultureInfo.InvariantCulture), "active", "/benefits", 320));
        }

        if (currentUser.Can(Permissions.IntegrationsManage))
        {
            var disabled = await db.Set<WebhookSubscription>().CountAsync(s => s.Status == WebhookSubscriptionStatus.Disabled, ct);
            actions.Add(new DashboardAction("Webhooks disabled after repeated failures", "/settings/webhooks", disabled, 330));
        }

        return new DashboardContribution(stats, actions);
    }

    private async Task<DashboardContribution> WorkerAsync(CancellationToken ct)
    {
        if (currentUser.WorkerId is not { } workerId)
        {
            return DashboardContribution.Empty;
        }

        var worker = await db.Set<Worker>().FirstOrDefaultAsync(w => w.Id == workerId, ct);
        if (worker is null)
        {
            return DashboardContribution.Empty;
        }

        var stats = new List<DashboardStat>();
        var actions = new List<DashboardAction>();
        var today = clock.Today();
        if (worker.Type == WorkerType.EorEmployee)
        {
            var annual = await balances.ForAsync(workerId, LeaveType.Annual, today.Year, ct);
            if (annual.IsOpen)
            {
                stats.Add(new DashboardStat("Annual leave left", annual.Available.ToString("0.#", CultureInfo.InvariantCulture) + " days",
                    annual.Pending > 0m ? annual.Pending.ToString("0.#", CultureInfo.InvariantCulture) + " pending approval" : today.Year.ToString(CultureInfo.InvariantCulture), "/me/time-off", 300));
            }

            var open = await db.Set<ExpenseClaim>().CountAsync(c => c.WorkerId == workerId && (c.Status == ExpenseClaimStatus.Submitted || c.Status == ExpenseClaimStatus.Approved), ct);
            var rejected = await db.Set<ExpenseClaim>().CountAsync(c => c.WorkerId == workerId && c.Status == ExpenseClaimStatus.Rejected, ct);
            stats.Add(new DashboardStat("Expenses in progress", open.ToString(CultureInfo.InvariantCulture), "awaiting review or payroll", "/me/expenses", 310));
            actions.Add(new DashboardAction("Expense claims to correct and resubmit", "/me/expenses", rejected, 310));
        }

        // Plans in one country are a short list; eligibility is domain logic, so it is evaluated in memory.
        var plans = await db.Set<BenefitPlan>().Where(p => p.CountryCode == worker.CountryCode && p.Status == BenefitPlanStatus.Active).Take(100).ToListAsync(ct);
        var answered = await db.Set<BenefitEnrollment>().Where(e => e.WorkerId == workerId && e.Status != EnrollmentStatus.Ended).Select(e => e.PlanId).ToListAsync(ct);
        var toDecide = plans.Count(p => !answered.Contains(p.Id) && p.IneligibilityReason(worker) is null && p.IsOpenFor(today, worker.StartDate));
        actions.Add(new DashboardAction("Benefit plans you can enroll in", "/me/benefits", toDecide, 320));
        return new DashboardContribution(stats, actions);
    }
}
