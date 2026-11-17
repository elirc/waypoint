using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Waypoint.Application.Abstractions;
using Waypoint.Application.Common;
using Waypoint.Application.Reporting;
using Waypoint.Domain.Identity;
using Waypoint.Domain.TimeOff;
using Waypoint.Domain.Workforce;

namespace Waypoint.Application.TimeOff;

public sealed record LeaveRequestDto(
    Guid Id, Guid WorkerId, string WorkerName, string CountryCode, LeaveType Type, DateOnly StartDate, DateOnly EndDate,
    bool StartsAtMidday, bool EndsAtMidday, decimal Days, LeaveRequestStatus Status, string? Note, DateTimeOffset RequestedAt,
    string? DecidedByName, DateTimeOffset? DecidedAt, string? DecisionNote);

public sealed record LedgerEntryDto(Guid Id, LeaveType Type, int LeaveYear, LeaveLedgerKind Kind, decimal Days, string Note, DateOnly EntryDate);

public sealed record HolidayDto(DateOnly Date, string Name);

public sealed record MyTimeOffDto(
    bool Eligible, string? IneligibleReason, string CountryCode, int Year,
    IReadOnlyList<LeaveBalanceDto> Balances, IReadOnlyList<LeaveBalanceDto> NextYearBalances,
    PagedResult<LeaveRequestDto> Requests, IReadOnlyList<LedgerEntryDto> Ledger, IReadOnlyList<HolidayDto> UpcomingHolidays);

public sealed record WorkerBalancesDto(Guid WorkerId, string WorkerName, string CountryCode, IReadOnlyList<LeaveBalanceDto> Balances);

public sealed record WorkerLedgerDto(Guid WorkerId, string WorkerName, string CountryCode, int Year, IReadOnlyList<LeaveBalanceDto> Balances, IReadOnlyList<LedgerEntryDto> Entries);

public sealed record CalendarEntryDto(Guid WorkerId, string WorkerName, string CountryCode, LeaveType Type, DateOnly StartDate, DateOnly EndDate, LeaveRequestStatus Status, bool StartsAtMidday, bool EndsAtMidday);

public sealed record TeamCalendarDto(int Year, int Month, IReadOnlyList<CalendarEntryDto> Entries, bool Truncated);

internal static class LeaveText
{
    public static string Days(decimal days) => days.ToString("0.#", CultureInfo.InvariantCulture) + (days == 1m ? " day" : " days");

    public static string Range(DateOnly start, DateOnly end) => start == end
        ? start.ToString("d MMM yyyy", CultureInfo.InvariantCulture)
        : $"{start.ToString("d MMM", CultureInfo.InvariantCulture)} – {end.ToString("d MMM yyyy", CultureInfo.InvariantCulture)}";
}

/// <summary>Read side of time off. Staff queries start from <see cref="ManagerScope.VisibleWorkers"/>, so a people manager only ever sees direct reports.</summary>
public sealed class TimeOffQueries(IAppDb db, ICurrentUser currentUser, LeaveBalances balances, TimeProvider clock) : IUseCase
{
    public const int CalendarLimit = 300;

    /// <summary>Everything the worker's own time-off page needs, in sequential queries.</summary>
    public async Task<MyTimeOffDto> MineAsync(PageRequest page, CancellationToken ct)
    {
        var workerId = currentUser.RequireWorkerId();
        var worker = await db.Set<Worker>().FirstOrDefaultAsync(w => w.Id == workerId, ct) ?? throw new NotFoundException("Worker");
        var today = clock.Today();
        var reason = TimeOffRules.IneligibilityReason(worker);

        var requests = await Project(Rows(db.Set<Worker>().Where(w => w.Id == workerId))
            .OrderByDescending(x => x.Request.StartDate).ThenBy(x => x.Request.Id))
            .ToPagedAsync(page, ct);
        var current = (await balances.ForWorkersAsync([workerId], today.Year, ct))[workerId];
        var next = (await balances.ForWorkersAsync([workerId], today.Year + 1, ct))[workerId];
        var ledger = await LedgerEntriesAsync(workerId, today.Year, ct);
        var holidays = HolidayCalendar.For(worker.CountryCode, today.Year).Concat(HolidayCalendar.For(worker.CountryCode, today.Year + 1))
            .Where(h => h.Date >= today).OrderBy(h => h.Date).Take(6).Select(h => new HolidayDto(h.Date, h.Name)).ToList();

        return new MyTimeOffDto(reason is null, reason, worker.CountryCode, today.Year, current, next.Any(b => b.IsOpen) ? next : [], requests, ledger, holidays);
    }

    public async Task<PagedResult<LeaveRequestDto>> ListAsync(LeaveRequestStatus? status, PageRequest page, CancellationToken ct)
    {
        currentUser.Require(Permissions.TimeOffApprove);
        var query = Rows(ManagerScope.VisibleWorkers(db, currentUser));
        if (status is { } wanted)
        {
            query = query.Where(x => x.Request.Status == wanted);
        }

        // The approval queue is worked soonest-leave-first; history reads newest-first.
        query = status == LeaveRequestStatus.Pending
            ? query.OrderBy(x => x.Request.StartDate).ThenBy(x => x.Request.Id)
            : query.OrderByDescending(x => x.Request.RequestedAt).ThenBy(x => x.Request.Id);
        return await Project(query).ToPagedAsync(page, ct);
    }

    public async Task<LeaveRequestDto> GetAsync(Guid requestId, CancellationToken ct)
    {
        var request = await Project(Rows(db.Set<Worker>()).Where(x => x.Request.Id == requestId)).FirstOrDefaultAsync(ct) ?? throw new NotFoundException("Leave request");
        if (request.WorkerId == currentUser.WorkerId)
        {
            return request;
        }

        currentUser.Require(Permissions.TimeOffApprove);
        var visible = await ManagerScope.VisibleWorkers(db, currentUser).AnyAsync(w => w.Id == request.WorkerId, ct);
        return visible ? request : throw new NotFoundException("Leave request");
    }

    /// <summary>Pending and approved leave that touches the month, for the team calendar.</summary>
    public async Task<TeamCalendarDto> CalendarAsync(int year, int month, CancellationToken ct)
    {
        currentUser.Require(Permissions.TimeOffApprove);
        var today = clock.Today();
        if (year is < 2000 or > 2100 || month is < 1 or > 12)
        {
            (year, month) = (today.Year, today.Month);
        }

        var first = new DateOnly(year, month, 1);
        var last = first.AddMonths(1).AddDays(-1);
        var entries = await (
            from request in db.Set<LeaveRequest>()
            join worker in ManagerScope.VisibleWorkers(db, currentUser) on request.WorkerId equals worker.Id
            where (request.Status == LeaveRequestStatus.Approved || request.Status == LeaveRequestStatus.Pending)
                && request.StartDate <= last && request.EndDate >= first
            orderby worker.FirstName, worker.LastName, worker.Id, request.StartDate
            select new CalendarEntryDto(worker.Id, worker.FirstName + " " + worker.LastName, worker.CountryCode, request.Type, request.StartDate, request.EndDate, request.Status, request.StartsAtMidday, request.EndsAtMidday))
            .Take(CalendarLimit + 1).ToListAsync(ct);
        return new TeamCalendarDto(year, month, entries.Take(CalendarLimit).ToList(), entries.Count > CalendarLimit);
    }

    public async Task<PagedResult<WorkerBalancesDto>> BalancesAsync(int year, PageRequest page, CancellationToken ct)
    {
        currentUser.Require(Permissions.TimeOffApprove);
        var workers = await ManagerScope.VisibleWorkers(db, currentUser)
            .Where(w => w.Type == WorkerType.EorEmployee && (w.Status == WorkerStatus.Active || w.Status == WorkerStatus.Offboarding))
            .OrderBy(w => w.FirstName).ThenBy(w => w.LastName).ThenBy(w => w.Id)
            .Select(w => new { w.Id, Name = w.FirstName + " " + w.LastName, w.CountryCode })
            .ToPagedAsync(page, ct);
        var byWorker = await balances.ForWorkersAsync(workers.Items.Select(w => w.Id).ToList(), year, ct);
        return new PagedResult<WorkerBalancesDto>(
            workers.Items.Select(w => new WorkerBalancesDto(w.Id, w.Name, w.CountryCode, byWorker[w.Id])).ToList(), workers.Page, workers.PageSize, workers.TotalCount);
    }

    /// <summary>The line-by-line explanation of one worker's balances — for HR, the worker's manager, or the worker.</summary>
    public async Task<WorkerLedgerDto> LedgerAsync(Guid workerId, int year, CancellationToken ct)
    {
        Worker? worker;
        if (currentUser.WorkerId == workerId)
        {
            worker = await db.Set<Worker>().FirstOrDefaultAsync(w => w.Id == workerId, ct);
        }
        else
        {
            currentUser.Require(Permissions.TimeOffApprove);
            worker = await ManagerScope.VisibleWorkers(db, currentUser).FirstOrDefaultAsync(w => w.Id == workerId, ct);
        }

        if (worker is null)
        {
            throw new NotFoundException("Worker");
        }

        var summary = (await balances.ForWorkersAsync([workerId], year, ct))[workerId];
        return new WorkerLedgerDto(worker.Id, worker.FullName, worker.CountryCode, year, summary, await LedgerEntriesAsync(workerId, year, ct));
    }

    private async Task<IReadOnlyList<LedgerEntryDto>> LedgerEntriesAsync(Guid workerId, int year, CancellationToken ct) =>
        await db.Set<LeaveLedgerEntry>()
            .Where(e => e.WorkerId == workerId && e.LeaveYear == year)
            .OrderByDescending(e => e.CreatedAt).ThenBy(e => e.Id)
            .Take(200) // a worker-year has a few dozen movements; the cap only guards against pathological data
            .Select(e => new LedgerEntryDto(e.Id, e.Type, e.LeaveYear, e.Kind, e.Days, e.Note, e.EntryDate))
            .ToListAsync(ct);

    // Filter and order on the entities (Rows), project to the DTO last (Project): EF cannot translate a Where/OrderBy
    // that reads a property of a record built through its constructor.
    private IQueryable<Row> Rows(IQueryable<Worker> workers) =>
        from request in db.Set<LeaveRequest>()
        join worker in workers on request.WorkerId equals worker.Id
        select new Row { Request = request, Worker = worker };

    private static IQueryable<LeaveRequestDto> Project(IQueryable<Row> rows) => rows.Select(x => new LeaveRequestDto(
        x.Request.Id, x.Worker.Id, x.Worker.FirstName + " " + x.Worker.LastName, x.Worker.CountryCode, x.Request.Type, x.Request.StartDate, x.Request.EndDate,
        x.Request.StartsAtMidday, x.Request.EndsAtMidday, x.Request.Days, x.Request.Status, x.Request.Note, x.Request.RequestedAt,
        x.Request.DecidedByName, x.Request.DecidedAt, x.Request.DecisionNote));

    private sealed class Row
    {
        public LeaveRequest Request { get; init; } = null!;

        public Worker Worker { get; init; } = null!;
    }
}

internal static class TimeOffRules
{
    /// <summary>Null if the worker can use time off; otherwise the explanation shown instead of the form.</summary>
    public static string? IneligibilityReason(Worker worker) =>
        worker.Type != WorkerType.EorEmployee ? "Time off is tracked for employees. As a contractor you arrange time away directly with your client."
        : worker.Status is not (WorkerStatus.Active or WorkerStatus.Offboarding) ? "Time off opens once your engagement is active."
        : null;

    /// <summary>Loads a request the caller may approve or reject: holds the permission, covers the worker, and is not the worker.</summary>
    public static async Task<(LeaveRequest Request, Worker Worker)> LoadDecidableAsync(IAppDb db, ICurrentUser currentUser, Guid requestId, CancellationToken ct)
    {
        currentUser.Require(Permissions.TimeOffApprove);
        var request = await db.Set<LeaveRequest>().FirstOrDefaultAsync(r => r.Id == requestId, ct) ?? throw new NotFoundException("Leave request");
        var worker = await db.Set<Worker>().FirstAsync(w => w.Id == request.WorkerId, ct);
        if (currentUser.WorkerId == request.WorkerId)
        {
            // Checked before the scope rule so the person gets an explanation, not a puzzling "not found" for their own request.
            throw new ForbiddenException("You cannot decide your own leave request. Ask HR or your manager.");
        }

        if (!ManagerScope.Covers(currentUser, worker))
        {
            // 404, not 403: a manager must not learn that another team's request exists.
            throw new NotFoundException("Leave request");
        }

        return (request, worker);
    }
}

/// <param name="WorkerId">Leave empty to request for yourself. HR (timeoff.manage) may record leave for someone else.</param>
public sealed record SubmitLeaveRequestCommand(LeaveType Type, DateOnly? StartDate, DateOnly? EndDate, bool StartsAtMidday = false, bool EndsAtMidday = false, string? Note = null, Guid? WorkerId = null);

public sealed class SubmitLeaveRequest(IAppDb db, ICurrentUser currentUser, LeaveBalances balances, IAuditLog audit, INotifier notifier, TimeProvider clock) : IUseCase
{
    public async Task<Guid> Handle(SubmitLeaveRequestCommand command, CancellationToken ct)
    {
        Guid workerId;
        var onBehalf = command.WorkerId is { } target && target != currentUser.WorkerId;
        if (onBehalf)
        {
            currentUser.Require(Permissions.TimeOffManage);
            workerId = command.WorkerId!.Value;
        }
        else
        {
            workerId = currentUser.RequireWorkerId();
        }

        var worker = await db.Set<Worker>().FirstOrDefaultAsync(w => w.Id == workerId, ct) ?? throw new NotFoundException("Worker");
        var validator = new Validator()
            .Must(Enum.IsDefined(command.Type), "type", "Choose a leave type.")
            .Must(command.StartDate is not null, "startDate", "Choose the first day.")
            .Must(command.EndDate is not null, "endDate", "Choose the last day.")
            .Must(command.StartDate is null || command.EndDate is null || command.EndDate >= command.StartDate, "endDate", "The last day cannot be before the first day.")
            .MaxLength(command.Note, "note", "Note", 500);
        validator.ThrowIfInvalid();
        if (TimeOffRules.IneligibilityReason(worker) is { } reason)
        {
            throw new ConflictException(reason);
        }

        var (start, end) = (command.StartDate!.Value, command.EndDate!.Value);
        validator
            .Must(worker.StartDate is not { } engagedFrom || start >= engagedFrom, "startDate", "Leave cannot start before the employment start date.")
            .Must(worker.EndDate is not { } engagedTo || end <= engagedTo, "endDate", "Leave cannot run past the employment end date.");
        validator.ThrowIfInvalid();

        var today = clock.Today();
        var now = clock.GetUtcNow();
        var parts = LeaveCalculator.WorkingDays(worker.CountryCode, start, end, command.StartsAtMidday, command.EndsAtMidday);
        var request = LeaveRequest.Submit(worker.OrganizationId, worker.Id, command.Type, start, end, command.StartsAtMidday, command.EndsAtMidday, parts, command.Note, today, now);

        // From here on we read state and then write based on it; the account bump makes a concurrent submit/approve for
        // the same worker fail instead of both passing the checks below.
        await balances.TouchAccountAsync(worker.OrganizationId, worker.Id, ct);

        var overlap = await db.Set<LeaveRequest>()
            .Where(r => r.WorkerId == worker.Id && (r.Status == LeaveRequestStatus.Pending || r.Status == LeaveRequestStatus.Approved) && r.StartDate <= end && r.EndDate >= start)
            .OrderBy(r => r.StartDate).ThenBy(r => r.Id)
            .FirstOrDefaultAsync(ct);
        if (overlap is not null)
        {
            validator.Add("startDate", $"These dates overlap {overlap.Status.ToString().ToLowerInvariant()} {overlap.Type.ToString().ToLowerInvariant()} leave on {LeaveText.Range(overlap.StartDate, overlap.EndDate)}.");
        }
        else if (LeaveTypes.TracksBalance(command.Type))
        {
            var balance = await balances.ForAsync(worker.Id, command.Type, request.LeaveYear, ct);
            if (!balance.IsOpen)
            {
                validator.Add("startDate", $"The {request.LeaveYear} leave year has not been opened yet. Ask HR to open it.");
            }
            else if (balance.Available < request.Days)
            {
                validator.Add("endDate", $"That is {LeaveText.Days(request.Days)}, but only {LeaveText.Days(Math.Max(0m, balance.Available))} of {command.Type.ToString().ToLowerInvariant()} leave are available for {request.LeaveYear}.");
            }
        }

        validator.ThrowIfInvalid();

        db.Set<LeaveRequest>().Add(request);
        db.Set<LeaveDay>().AddRange(parts.Select(p => LeaveDay.Create(request, p)));
        audit.Record("leave_request.submitted", nameof(LeaveRequest), request.Id,
            $"{(onBehalf ? $"Recorded for {worker.FullName}: " : "Requested ")}{LeaveText.Days(request.Days)} of {command.Type.ToString().ToLowerInvariant()} leave, {LeaveText.Range(start, end)}");

        var summary = $"{worker.FullName}: {LeaveText.Days(request.Days)} of {command.Type.ToString().ToLowerInvariant()} leave, {LeaveText.Range(start, end)}.";
        if (worker.ManagerWorkerId is { } managerId)
        {
            await notifier.NotifyWorkerAsync(managerId, "Leave request to approve", summary, "/time-off", ct);
        }

        await notifier.NotifyPermissionAsync(Permissions.TimeOffManage, "Leave request to approve", summary, "/time-off", ct);
        if (onBehalf)
        {
            await notifier.NotifyWorkerAsync(worker.Id, "Leave recorded for you", $"{currentUser.DisplayName} recorded {LeaveText.Days(request.Days)} of leave, {LeaveText.Range(start, end)}.", "/me/time-off", ct);
        }

        await db.SaveChangesAsync(ct);
        return request.Id;
    }
}

public sealed record RejectLeaveRequestCommand(Guid RequestId, string Reason);

/// <summary>Approve or reject. Approval is the moment the days leave the balance: one ledger entry, same transaction.</summary>
public sealed class DecideLeaveRequest(IAppDb db, ICurrentUser currentUser, LeaveBalances balances, IAuditLog audit, INotifier notifier, TimeProvider clock) : IUseCase
{
    public async Task ApproveAsync(Guid requestId, CancellationToken ct)
    {
        var (request, worker) = await TimeOffRules.LoadDecidableAsync(db, currentUser, requestId, ct);
        await balances.TouchAccountAsync(request.OrganizationId, request.WorkerId, ct);
        if (LeaveTypes.TracksBalance(request.Type) && request.Status == LeaveRequestStatus.Pending)
        {
            // Re-checked at approval: the balance may have changed since submission (an adjustment, a policy change).
            var balance = await balances.ForAsync(request.WorkerId, request.Type, request.LeaveYear, ct);
            var left = balance.Granted - balance.Taken;
            if (left < request.Days)
            {
                throw new ConflictException($"{worker.FullName} has only {LeaveText.Days(Math.Max(0m, left))} of {request.Type.ToString().ToLowerInvariant()} leave left for {request.LeaveYear}; this request needs {LeaveText.Days(request.Days)}.");
            }
        }

        request.Approve(currentUser.UserId, currentUser.DisplayName, clock.GetUtcNow());
        if (LeaveTypes.TracksBalance(request.Type))
        {
            db.Set<LeaveLedgerEntry>().Add(LeaveLedgerEntry.Taken(request, clock.Today()));
        }

        audit.Record("leave_request.approved", nameof(LeaveRequest), request.Id, $"Approved {LeaveText.Days(request.Days)} of {request.Type.ToString().ToLowerInvariant()} leave for {worker.FullName}, {LeaveText.Range(request.StartDate, request.EndDate)}");
        await notifier.NotifyWorkerAsync(request.WorkerId, "Leave approved", $"Your {request.Type.ToString().ToLowerInvariant()} leave, {LeaveText.Range(request.StartDate, request.EndDate)}, was approved by {currentUser.DisplayName}.", "/me/time-off", ct);
        await db.SaveChangesAsync(ct);
    }

    public async Task RejectAsync(RejectLeaveRequestCommand command, CancellationToken ct)
    {
        var (request, worker) = await TimeOffRules.LoadDecidableAsync(db, currentUser, command.RequestId, ct);
        new Validator().Required(command.Reason, "reason", "Reason", 500).ThrowIfInvalid();
        await balances.TouchAccountAsync(request.OrganizationId, request.WorkerId, ct);
        request.Reject(currentUser.UserId, currentUser.DisplayName, command.Reason, clock.GetUtcNow());
        audit.Record("leave_request.rejected", nameof(LeaveRequest), request.Id, $"Rejected leave for {worker.FullName}, {LeaveText.Range(request.StartDate, request.EndDate)}", new { reason = request.DecisionNote });
        await notifier.NotifyWorkerAsync(request.WorkerId, "Leave not approved", $"Your leave request, {LeaveText.Range(request.StartDate, request.EndDate)}, was not approved: {request.DecisionNote}", "/me/time-off", ct);
        await db.SaveChangesAsync(ct);
    }
}

/// <summary>The worker (or HR) withdraws a request. Approved leave that is cancelled gives its days back as a new ledger entry.</summary>
public sealed class CancelLeaveRequest(IAppDb db, ICurrentUser currentUser, LeaveBalances balances, IAuditLog audit, INotifier notifier, TimeProvider clock) : IUseCase
{
    public async Task Handle(Guid requestId, CancellationToken ct)
    {
        if (!currentUser.IsAuthenticated)
        {
            throw new ForbiddenException("Sign in to cancel a leave request.");
        }

        var request = await db.Set<LeaveRequest>().FirstOrDefaultAsync(r => r.Id == requestId, ct) ?? throw new NotFoundException("Leave request");
        var isOwner = currentUser.WorkerId == request.WorkerId;
        if (!isOwner && !currentUser.Can(Permissions.TimeOffManage))
        {
            throw new NotFoundException("Leave request");
        }

        if (request.Type == LeaveType.Unpaid && await db.Set<LeaveDay>().AnyAsync(d => d.RequestId == request.Id && d.PayrollRunId != null, ct))
        {
            throw new ConflictException("Part of this leave was already deducted in a payroll run, so it cannot be cancelled. Ask HR to correct it in the next run.");
        }

        var worker = await db.Set<Worker>().FirstAsync(w => w.Id == request.WorkerId, ct);
        await balances.TouchAccountAsync(request.OrganizationId, request.WorkerId, ct);
        var wasApproved = request.Cancel(clock.Today(), clock.GetUtcNow());
        if (wasApproved && LeaveTypes.TracksBalance(request.Type))
        {
            // Never delete the "Taken" entry: the ledger only grows. The balance is restored by an opposite entry.
            db.Set<LeaveLedgerEntry>().Add(LeaveLedgerEntry.Restored(request, clock.Today()));
        }

        audit.Record("leave_request.cancelled", nameof(LeaveRequest), request.Id, $"Cancelled {(wasApproved ? "approved" : "pending")} leave for {worker.FullName}, {LeaveText.Range(request.StartDate, request.EndDate)}");
        if (isOwner && wasApproved)
        {
            var text = $"{worker.FullName} cancelled approved leave, {LeaveText.Range(request.StartDate, request.EndDate)}.";
            if (worker.ManagerWorkerId is { } managerId)
            {
                await notifier.NotifyWorkerAsync(managerId, "Leave cancelled", text, "/time-off?tab=calendar", ct);
            }

            await notifier.NotifyPermissionAsync(Permissions.TimeOffManage, "Leave cancelled", text, "/time-off?tab=calendar", ct);
        }
        else if (!isOwner)
        {
            await notifier.NotifyWorkerAsync(request.WorkerId, "Leave cancelled", $"{currentUser.DisplayName} cancelled your leave, {LeaveText.Range(request.StartDate, request.EndDate)}.", "/me/time-off", ct);
        }

        await db.SaveChangesAsync(ct);
    }
}

// ── Policies, leave years and manual adjustments (HR) ───────────────────────

public sealed record LeavePolicyRowDto(string CountryCode, string CountryName, LeaveType Type, decimal AnnualDays, decimal CarryOverCapDays, decimal StatutoryFloor, bool IsDefault);

public sealed record LeavePoliciesDto(IReadOnlyList<LeavePolicyRowDto> Rows, int CurrentYear, int EmployeesWithoutCurrentYear, int EmployeesWithoutNextYear);

public sealed record SaveLeavePolicyCommand(string CountryCode, LeaveType Type, decimal? AnnualDays, decimal? CarryOverCapDays);

public sealed record AdjustLeaveBalanceCommand(Guid WorkerId, LeaveType Type, int Year, decimal? Days, string Reason);

public sealed class ManageLeavePolicies(IAppDb db, ICurrentUser currentUser, LeaveBalances balances, IAuditLog audit, INotifier notifier, TimeProvider clock) : IUseCase
{
    private const int BatchSize = 200;

    /// <summary>One row per (country, type) for every country the organization employs people in or has a saved policy for.</summary>
    public async Task<LeavePoliciesDto> ListAsync(CancellationToken ct)
    {
        currentUser.Require(Permissions.TimeOffManage);
        var employeeCountries = await ActiveEmployees().Select(w => w.CountryCode).Distinct().ToListAsync(ct);
        var saved = await db.Set<LeavePolicy>().Select(p => p.CountryCode).Distinct().ToListAsync(ct);
        var rows = new List<LeavePolicyRowDto>();
        foreach (var code in employeeCountries.Concat(saved).Where(Domain.Countries.CountryCatalog.IsSupported).Distinct(StringComparer.Ordinal)
                     .OrderBy(c => Domain.Countries.CountryCatalog.Get(c).Name, StringComparer.Ordinal))
        {
            foreach (var type in LeaveTypes.WithBalance)
            {
                var entitlement = await balances.EntitlementAsync(code, type, ct);
                rows.Add(new LeavePolicyRowDto(code, Domain.Countries.CountryCatalog.Get(code).Name, type, entitlement.AnnualDays, entitlement.CarryOverCapDays, LeavePolicy.StatutoryFloor(code, type), entitlement.IsDefault));
            }
        }

        var year = clock.Today().Year;
        var employees = await ActiveEmployees().CountAsync(ct);
        return new LeavePoliciesDto(rows, year, employees - await WithGrantAsync(year, ct), employees - await WithGrantAsync(year + 1, ct));
    }

    /// <summary>Creates or changes the policy. It affects FUTURE grants; balances already granted are corrected with an adjustment.</summary>
    public async Task SaveAsync(SaveLeavePolicyCommand command, CancellationToken ct)
    {
        currentUser.Require(Permissions.TimeOffManage);
        var country = Domain.Countries.CountryCatalog.Find(command.CountryCode);
        var validator = new Validator()
            .Must(country is not null, "countryCode", "Choose a supported country.")
            .Must(LeaveTypes.TracksBalance(command.Type) && Enum.IsDefined(command.Type), "type", "Choose annual, sick or parental leave.")
            .Must(command.AnnualDays is >= 0m and <= LeavePolicy.MaxDays, "annualDays", "Enter the days per year (0–366).")
            .Must(command.CarryOverCapDays is >= 0m, "carryOverCapDays", "Enter the carry-over cap (0 for none).");
        validator.ThrowIfInvalid();
        var (annual, cap) = (command.AnnualDays!.Value, command.CarryOverCapDays!.Value);
        var floor = LeavePolicy.StatutoryFloor(country!.Code, command.Type);
        validator
            .Must(annual >= floor, "annualDays", $"{country.Name} requires at least {floor:0.#} days of annual leave. A policy can be more generous, never less.")
            .Must(LeavePolicy.IsHalfDayStep(annual), "annualDays", "Use whole or half days.")
            .Must(LeavePolicy.IsHalfDayStep(cap) && cap <= annual, "carryOverCapDays", "The cap must be whole or half days, and no more than the annual entitlement.");
        validator.ThrowIfInvalid();

        var policy = await db.Set<LeavePolicy>().FirstOrDefaultAsync(p => p.CountryCode == country.Code && p.Type == command.Type, ct);
        if (policy is null)
        {
            policy = LeavePolicy.Create(currentUser.OrganizationId, country.Code, command.Type, annual, cap);
            db.Set<LeavePolicy>().Add(policy);
        }
        else
        {
            policy.Change(annual, cap);
        }

        audit.Record("leave_policy.saved", nameof(LeavePolicy), policy.Id, $"{country.Name} {command.Type.ToString().ToLowerInvariant()} leave: {annual:0.#} days a year, carry over up to {cap:0.#}", new { country = country.Code, type = command.Type, annualDays = annual, carryOverCapDays = cap });
        await db.SaveChangesAsync(ct);
        balances.ForgetPolicies();
    }

    /// <summary>Removes the organization's override so the country default applies again.</summary>
    public async Task ResetAsync(string countryCode, LeaveType type, CancellationToken ct)
    {
        currentUser.Require(Permissions.TimeOffManage);
        var policy = await db.Set<LeavePolicy>().FirstOrDefaultAsync(p => p.CountryCode == countryCode && p.Type == type, ct) ?? throw new NotFoundException("Leave policy");
        db.Set<LeavePolicy>().Remove(policy);
        audit.Record("leave_policy.reset", nameof(LeavePolicy), policy.Id, $"Reset {countryCode} {type.ToString().ToLowerInvariant()} leave to the country default");
        await db.SaveChangesAsync(ct);
        balances.ForgetPolicies();
    }

    /// <summary>
    /// Grants the year's entitlement (plus capped carry-over) to every active employee who does not have it yet.
    /// Idempotent, so it is safe to press twice and safe to run again after new people join.
    /// </summary>
    /// <returns>The number of ledger entries written.</returns>
    public async Task<int> OpenYearAsync(int year, CancellationToken ct)
    {
        currentUser.Require(Permissions.TimeOffManage);
        var today = clock.Today();
        if (year != today.Year && year != today.Year + 1)
        {
            throw new ValidationException(new Dictionary<string, string[]> { ["year"] = [$"Only {today.Year} or {today.Year + 1} can be opened."] });
        }

        var added = 0;
        for (var skip = 0; ; skip += BatchSize)
        {
            // Batches bound memory for a large workforce. Granting does not change any worker row, so offset paging is stable.
            var batch = await ActiveEmployees().OrderBy(w => w.Id).Skip(skip).Take(BatchSize).ToListAsync(ct);
            if (batch.Count == 0)
            {
                break;
            }

            added += await balances.GrantYearAsync(batch, year, today, ct);
        }

        audit.Record("leave_year.opened", "LeaveYear", currentUser.OrganizationId, $"Opened the {year} leave year: {added} ledger entries written", new { year, entries = added });
        await db.SaveChangesAsync(ct);
        return added;
    }

    public async Task AdjustAsync(AdjustLeaveBalanceCommand command, CancellationToken ct)
    {
        currentUser.Require(Permissions.TimeOffManage);
        var today = clock.Today();
        new Validator()
            .Must(LeaveTypes.TracksBalance(command.Type) && Enum.IsDefined(command.Type), "type", "Choose annual, sick or parental leave.")
            .Must(command.Days is { } d && d != 0m && LeavePolicy.IsHalfDayStep(d) && Math.Abs(d) <= LeavePolicy.MaxDays, "days", "Enter the days to add (or a negative number to remove), in whole or half days.")
            .Must(command.Year == today.Year || command.Year == today.Year + 1 || command.Year == today.Year - 1, "year", "Choose last year, this year or next year.")
            .Required(command.Reason, "reason", "Reason", 300)
            .ThrowIfInvalid();
        var worker = await db.Set<Worker>().FirstOrDefaultAsync(w => w.Id == command.WorkerId, ct) ?? throw new NotFoundException("Worker");
        if (currentUser.WorkerId == worker.Id)
        {
            throw new ForbiddenException("You cannot adjust your own leave balance. Ask another HR manager or an admin.");
        }

        if (worker.Type != WorkerType.EorEmployee)
        {
            throw new ConflictException("Only employees have leave balances.");
        }

        await balances.TouchAccountAsync(worker.OrganizationId, worker.Id, ct);
        var entry = LeaveLedgerEntry.Adjustment(worker.OrganizationId, worker.Id, command.Type, command.Year, command.Days!.Value, command.Reason, today);
        db.Set<LeaveLedgerEntry>().Add(entry);
        audit.Record("leave_balance.adjusted", nameof(LeaveLedgerEntry), entry.Id, $"Adjusted {worker.FullName}'s {command.Year} {command.Type.ToString().ToLowerInvariant()} leave by {command.Days:+0.#;-0.#} days: {entry.Note}", new { workerId = worker.Id, days = command.Days, year = command.Year });
        await notifier.NotifyWorkerAsync(worker.Id, "Leave balance adjusted", $"Your {command.Year} {command.Type.ToString().ToLowerInvariant()} leave balance changed by {command.Days:+0.#;-0.#} days: {entry.Note}", "/me/time-off", ct);
        await db.SaveChangesAsync(ct);
    }

    private IQueryable<Worker> ActiveEmployees() =>
        db.Set<Worker>().Where(w => w.Type == WorkerType.EorEmployee && (w.Status == WorkerStatus.Active || w.Status == WorkerStatus.Offboarding));

    private Task<int> WithGrantAsync(int year, CancellationToken ct) =>
        (from worker in ActiveEmployees()
         where db.Set<LeaveLedgerEntry>().Any(e => e.WorkerId == worker.Id && e.LeaveYear == year && e.Kind == LeaveLedgerKind.Grant && e.Type == LeaveType.Annual)
         select worker.Id).CountAsync(ct);
}
