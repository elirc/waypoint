using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Waypoint.Application.Abstractions;
using Waypoint.Application.Reporting;
using Waypoint.Domain.Common;
using Waypoint.Domain.Countries;
using Waypoint.Domain.TimeOff;
using Waypoint.Domain.Workforce;

namespace Waypoint.Application.TimeOff;

/// <summary>One leave type's position for one worker and year. Every figure is a sum over ledger entries.</summary>
public sealed record LeaveBalanceDto(LeaveType Type, int Year, decimal Granted, decimal Taken, decimal Pending, bool IsOpen)
{
    public decimal Available => Granted - Taken - Pending;
}

/// <summary>
/// Shared ledger logic for the time-off use cases: resolving entitlements, granting a leave year, reading balances.
/// Not a use case itself (it performs no authorization and never saves) — callers own the unit of work.
/// </summary>
public sealed class LeaveBalances(IAppDb db) : IScoped
{
    private Dictionary<(string Country, LeaveType Type), LeaveEntitlement>? _policies;

    /// <summary>The organization's policy for the country and type, or the country-aware default when none was saved.</summary>
    public async Task<LeaveEntitlement> EntitlementAsync(string countryCode, LeaveType type, CancellationToken ct)
    {
        // Policies are a handful of rows per organization (countries × three types), so one read serves the whole request.
        _policies ??= (await db.Set<LeavePolicy>().ToListAsync(ct)).ToDictionary(p => (p.CountryCode, p.Type), p => p.ToEntitlement());
        return _policies.TryGetValue((countryCode, type), out var saved) ? saved : LeaveDefaults.For(CountryCatalog.Get(countryCode), type);
    }

    public void ForgetPolicies() => _policies = null;

    /// <summary>
    /// Loads (or opens) the worker's serialisation row and bumps it. Call this in every use case that checks a balance
    /// or an overlap and then writes: a concurrent writer for the same worker then fails with a concurrency conflict.
    /// </summary>
    public async Task TouchAccountAsync(Guid organizationId, Guid workerId, CancellationToken ct)
    {
        var account = await db.Set<LeaveAccount>().FirstOrDefaultAsync(a => a.WorkerId == workerId, ct);
        if (account is null)
        {
            db.Set<LeaveAccount>().Add(LeaveAccount.Open(organizationId, workerId));
        }
        else
        {
            account.Bump();
        }
    }

    /// <summary>
    /// Writes the upfront grant (and carry-over from the previous year) for each employee who does not have one yet.
    /// Safe to call any number of times: entries are keyed, existing keys are skipped, and a unique index backs that up.
    /// </summary>
    /// <returns>The number of ledger entries added to the unit of work.</returns>
    public async Task<int> GrantYearAsync(IReadOnlyList<Worker> workers, int year, DateOnly today, CancellationToken ct)
    {
        var employees = workers.Where(w => w.Type == WorkerType.EorEmployee && w.StartDate is not null && CountryCatalog.IsSupported(w.CountryCode)).ToList();
        if (employees.Count == 0)
        {
            return 0;
        }

        var ids = employees.Select(w => w.Id).ToList();
        var existing = (await db.Set<LeaveLedgerEntry>()
            .Where(e => ids.Contains(e.WorkerId) && e.LeaveYear == year && (e.Kind == LeaveLedgerKind.Grant || e.Kind == LeaveLedgerKind.CarryOver))
            .Select(e => e.IdempotencyKey).ToListAsync(ct)).ToHashSet(StringComparer.Ordinal);
        var previous = (await db.Set<LeaveLedgerEntry>()
            .Where(e => ids.Contains(e.WorkerId) && e.LeaveYear == year - 1)
            .GroupBy(e => new { e.WorkerId, e.Type })
            .Select(g => new { g.Key.WorkerId, g.Key.Type, Days = g.Sum(e => e.Days) }).ToListAsync(ct))
            .ToDictionary(x => (x.WorkerId, x.Type), x => x.Days);
        var previousStart = new DateOnly(year - 1, 1, 1);
        var previousEnd = new DateOnly(year - 1, 12, 31);
        var previousPending = (await db.Set<LeaveRequest>()
            .Where(r => ids.Contains(r.WorkerId) && r.Status == LeaveRequestStatus.Pending && r.StartDate >= previousStart && r.StartDate <= previousEnd)
            .GroupBy(r => new { r.WorkerId, r.Type })
            .Select(g => new { g.Key.WorkerId, g.Key.Type, Days = g.Sum(r => r.Days) }).ToListAsync(ct))
            .ToDictionary(x => (x.WorkerId, x.Type), x => x.Days);
        var accounts = (await db.Set<LeaveAccount>().Where(a => ids.Contains(a.WorkerId)).ToListAsync(ct)).ToDictionary(a => a.WorkerId);

        var added = 0;
        foreach (var worker in employees)
        {
            var addedForWorker = 0;
            foreach (var type in LeaveTypes.WithBalance)
            {
                var entitlement = await EntitlementAsync(worker.CountryCode, type, ct);
                if (!existing.Contains(LeaveLedgerEntry.GrantKey(worker.Id, type, year)))
                {
                    var days = LeaveCalculator.ProratedEntitlement(entitlement.AnnualDays, worker.StartDate!.Value, year);
                    var note = days == entitlement.AnnualDays
                        ? $"{year} entitlement"
                        : string.Create(CultureInfo.InvariantCulture, $"{year} entitlement, prorated from {worker.StartDate:yyyy-MM-dd} ({entitlement.AnnualDays:0.#} days a year)");
                    db.Set<LeaveLedgerEntry>().Add(LeaveLedgerEntry.Grant(worker.OrganizationId, worker.Id, type, year, days, note, today));
                    addedForWorker++;
                }

                if (!existing.Contains(LeaveLedgerEntry.CarryOverKey(worker.Id, type, year)) && previous.TryGetValue((worker.Id, type), out var left))
                {
                    // Days still tied up in pending requests are not "unused" yet, so they do not carry over.
                    var carry = LeaveCalculator.CarryOver(left - previousPending.GetValueOrDefault((worker.Id, type)), entitlement.CarryOverCapDays);
                    if (carry > 0m)
                    {
                        db.Set<LeaveLedgerEntry>().Add(LeaveLedgerEntry.CarryOver(worker.OrganizationId, worker.Id, type, year, carry, today));
                        addedForWorker++;
                    }
                }
            }

            if (addedForWorker > 0)
            {
                if (accounts.TryGetValue(worker.Id, out var account))
                {
                    account.Bump();
                }
                else
                {
                    db.Set<LeaveAccount>().Add(LeaveAccount.Open(worker.OrganizationId, worker.Id));
                }
            }

            added += addedForWorker;
        }

        return added;
    }

    /// <summary>Balances for a set of workers in one year, as two grouped queries (never one query per worker).</summary>
    public async Task<Dictionary<Guid, IReadOnlyList<LeaveBalanceDto>>> ForWorkersAsync(IReadOnlyCollection<Guid> workerIds, int year, CancellationToken ct)
    {
        var sums = await db.Set<LeaveLedgerEntry>()
            .Where(e => workerIds.Contains(e.WorkerId) && e.LeaveYear == year)
            .GroupBy(e => new { e.WorkerId, e.Type, e.Kind })
            .Select(g => new { g.Key.WorkerId, g.Key.Type, g.Key.Kind, Days = g.Sum(e => e.Days) })
            .ToListAsync(ct);
        var yearStart = new DateOnly(year, 1, 1);
        var yearEnd = new DateOnly(year, 12, 31);
        var pending = await db.Set<LeaveRequest>()
            .Where(r => workerIds.Contains(r.WorkerId) && r.Status == LeaveRequestStatus.Pending && r.StartDate >= yearStart && r.StartDate <= yearEnd)
            .GroupBy(r => new { r.WorkerId, r.Type })
            .Select(g => new { g.Key.WorkerId, g.Key.Type, Days = g.Sum(r => r.Days) })
            .ToListAsync(ct);

        var result = new Dictionary<Guid, IReadOnlyList<LeaveBalanceDto>>();
        foreach (var workerId in workerIds)
        {
            var balances = new List<LeaveBalanceDto>();
            foreach (var type in LeaveTypes.WithBalance)
            {
                var mine = sums.Where(s => s.WorkerId == workerId && s.Type == type).ToList();
                var granted = mine.Where(s => s.Kind is LeaveLedgerKind.Grant or LeaveLedgerKind.CarryOver or LeaveLedgerKind.Adjustment).Sum(s => s.Days);
                var taken = -mine.Where(s => s.Kind is LeaveLedgerKind.Taken or LeaveLedgerKind.Restored).Sum(s => s.Days);
                var waiting = pending.Where(p => p.WorkerId == workerId && p.Type == type).Sum(p => p.Days);
                balances.Add(new LeaveBalanceDto(type, year, granted, taken, waiting, mine.Any(s => s.Kind == LeaveLedgerKind.Grant)));
            }

            result[workerId] = balances;
        }

        return result;
    }

    public async Task<LeaveBalanceDto> ForAsync(Guid workerId, LeaveType type, int year, CancellationToken ct) =>
        (await ForWorkersAsync([workerId], year, ct))[workerId].Single(b => b.Type == type);
}

/// <summary>
/// Opens a leave balance when a worker becomes active. Runs from the outbox, so it may run more than once for the
/// same event: the keyed ledger entries make a second run a no-op.
/// </summary>
public sealed class GrantLeaveOnActivation(IAppDb db, LeaveBalances balances, TimeProvider clock) : IOutboxSubscriber
{
    public bool Handles(string eventType) => eventType == "worker.activated";

    public async Task HandleAsync(OutboxEnvelope envelope, CancellationToken ct)
    {
        var activated = envelope.Payload<WorkerActivated>();
        var worker = await db.Set<Worker>().FirstOrDefaultAsync(w => w.Id == activated.WorkerId, ct);
        if (worker is null)
        {
            return; // deleted since, or the event belongs to a tenant that no longer exists
        }

        var today = clock.Today();
        // Someone activated ahead of their start date gets the balance for the year they start in.
        var year = Math.Max(today.Year, activated.StartDate.Year);
        await balances.GrantYearAsync([worker], year, today, ct);
        // No SaveChanges: the dispatcher commits our rows together with the "processed" flag.
    }
}

/// <summary>
/// Payroll seam: approved UNPAID leave days reach payroll one input per day (see docs/journal/33 for why per day).
/// "In the period" means dated on or before the period end and not yet included, so a day approved late is still
/// deducted by the next run instead of being lost.
/// </summary>
public sealed class UnpaidLeavePayrollInputs(IAppDb db, TimeProvider clock) : IPayrollInputProvider
{
    public const string SourceType = "leave_day";
    public const string Code = "UNPAID_LEAVE";

    public async Task<IReadOnlyList<PayrollInput>> GetInputsAsync(IReadOnlyCollection<Guid> workerIds, DateOnly periodStart, DateOnly periodEnd, CancellationToken ct)
    {
        if (workerIds.Count == 0)
        {
            return [];
        }

        var days = await (
            from day in db.Set<LeaveDay>()
            join request in db.Set<LeaveRequest>() on day.RequestId equals request.Id
            join worker in db.Set<Worker>() on day.WorkerId equals worker.Id
            where workerIds.Contains(day.WorkerId)
                && day.Type == LeaveType.Unpaid
                && request.Status == LeaveRequestStatus.Approved
                && day.PayrollRunId == null
                && day.Date <= periodEnd
            orderby day.Date, day.Id
            select new { day.Id, day.WorkerId, day.Date, day.Fraction, worker.Compensation.Currency }).ToListAsync(ct);

        return days.Select(d => new PayrollInput(
            d.WorkerId, PayrollInputKind.UnpaidLeaveDays, Code,
            "Unpaid leave " + d.Date.ToString("d MMM yyyy", CultureInfo.InvariantCulture) + (d.Fraction == 1m ? "" : " (half day)"),
            Money.Zero(d.Currency), d.Fraction, SourceType, d.Id)).ToList();
    }

    public async Task MarkIncludedAsync(IReadOnlyCollection<PayrollInput> inputs, Guid payrollRunId, CancellationToken ct)
    {
        var ids = inputs.Where(i => i.SourceType == SourceType).Select(i => i.SourceId).Distinct().ToList();
        if (ids.Count == 0)
        {
            return;
        }

        var days = await db.Set<LeaveDay>().Where(d => ids.Contains(d.Id)).ToListAsync(ct);
        if (days.Count != ids.Count)
        {
            throw new InvalidOperationException("Payroll tried to mark leave days that do not exist in this organization.");
        }

        var now = clock.GetUtcNow();
        days.ForEach(d => d.MarkIncluded(payrollRunId, now));
        // Flushed here, inside payroll's transaction, so "never returned again" does not depend on what the caller does next.
        await db.SaveChangesAsync(ct);
    }
}
