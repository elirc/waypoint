using Microsoft.EntityFrameworkCore;
using Waypoint.Application.Abstractions;
using Waypoint.Application.Common;
using Waypoint.Domain.Common;
using Waypoint.Domain.Countries;
using Waypoint.Domain.Identity;
using Waypoint.Domain.Pay;
using Waypoint.Domain.Workforce;

namespace Waypoint.Application.Pay;

// ─────────────────────────────────────────────────────────────────────────────
// Queries
// ─────────────────────────────────────────────────────────────────────────────

public sealed record PayrollRunSummaryDto(Guid Id, string CountryCode, string Currency, int Year, int Month, PayrollRunStatus Status, int EmployeeCount, Money TotalGross, Money TotalNet, Money TotalCost, DateOnly PayDate, uint Version);

/// <summary>A country/month the organization will have to run payroll for. <see cref="RunId"/> is null until someone starts the run.</summary>
public sealed record UpcomingPayrollDto(string CountryCode, int Year, int Month, DateOnly CutOffDate, DateOnly PayDate, int EligibleEmployees, Guid? RunId, PayrollRunStatus? Status);

public sealed record LeaverDto(Guid WorkerId, string Name, string CountryCode, DateOnly EndDate, int FinalYear, int FinalMonth, Guid? FinalRunId, PayrollRunStatus? FinalRunStatus);

public sealed record PayrollOverviewDto(IReadOnlyList<UpcomingPayrollDto> Upcoming, IReadOnlyList<LeaverDto> Leavers, PagedResult<PayrollRunSummaryDto> Runs);

public sealed class ListPayrollRuns(IAppDb db, ICurrentUser currentUser, TimeProvider clock) : IUseCase
{
    public async Task<PayrollOverviewDto> Handle(string? countryCode, int? year, PageRequest page, CancellationToken ct)
    {
        currentUser.Require(Permissions.PayrollRead);
        var today = clock.Today();
        var current = PayPeriod.Containing(today);

        // Upcoming: this month and next, for every country where somebody is payable.
        var upcoming = new List<UpcomingPayrollDto>();
        foreach (var period in new[] { current, current.Next })
        {
            var headcount = await db.Set<Worker>()
                .Where(PayrollEligibility.EmployeesEngaged(period.Start, period.End))
                .GroupBy(w => w.CountryCode)
                .Select(g => new { CountryCode = g.Key, Count = g.Count() })
                .ToListAsync(ct);
            var runs = await db.Set<PayrollRun>()
                .Where(r => r.Year == period.Year && r.Month == period.Month)
                .Select(r => new { r.Id, r.CountryCode, r.Status })
                .ToListAsync(ct);
            foreach (var country in headcount.Select(h => h.CountryCode).Union(runs.Select(r => r.CountryCode)).Order(StringComparer.Ordinal))
            {
                var run = runs.FirstOrDefault(r => r.CountryCode == country);
                upcoming.Add(new UpcomingPayrollDto(country, period.Year, period.Month, PayrollCalendar.CutOffDate(period), PayrollCalendar.PayDate(period),
                    headcount.FirstOrDefault(h => h.CountryCode == country)?.Count ?? 0, run?.Id, run?.Status));
            }
        }

        // Leavers: anyone whose last day is in the previous month or later — their final payslip is prorated.
        var leaverCutoff = current.Previous.Start;
        var leavers = await db.Set<Worker>()
            .Where(w => w.Type == WorkerType.EorEmployee && w.EndDate != null && w.EndDate >= leaverCutoff
                && (w.Status == WorkerStatus.Offboarding || w.Status == WorkerStatus.Ended))
            .OrderBy(w => w.EndDate).ThenBy(w => w.Id)
            .Take(25)
            .Select(w => new { w.Id, w.FirstName, w.LastName, w.CountryCode, EndDate = w.EndDate!.Value })
            .ToListAsync(ct);
        var leaverDtos = new List<LeaverDto>();
        if (leavers.Count > 0)
        {
            var countries = leavers.Select(l => l.CountryCode).Distinct().ToList();
            var finalRuns = await db.Set<PayrollRun>()
                .Where(r => countries.Contains(r.CountryCode) && r.PeriodEnd >= leaverCutoff)
                .Select(r => new { r.Id, r.CountryCode, r.Year, r.Month, r.Status })
                .ToListAsync(ct);
            foreach (var leaver in leavers)
            {
                var run = finalRuns.FirstOrDefault(r => r.CountryCode == leaver.CountryCode && r.Year == leaver.EndDate.Year && r.Month == leaver.EndDate.Month);
                leaverDtos.Add(new LeaverDto(leaver.Id, $"{leaver.FirstName} {leaver.LastName}", leaver.CountryCode, leaver.EndDate, leaver.EndDate.Year, leaver.EndDate.Month, run?.Id, run?.Status));
            }
        }

        var query = db.Set<PayrollRun>().AsNoTracking();
        if (!string.IsNullOrWhiteSpace(countryCode))
        {
            var code = countryCode.Trim().ToUpperInvariant();
            query = query.Where(r => r.CountryCode == code);
        }

        if (year is { } y)
        {
            query = query.Where(r => r.Year == y);
        }

        var paged = await query
            .OrderByDescending(r => r.Year).ThenByDescending(r => r.Month).ThenBy(r => r.CountryCode).ThenBy(r => r.Id)
            .ToPagedAsync(page, ct);
        return new PayrollOverviewDto(upcoming, leaverDtos,
            new PagedResult<PayrollRunSummaryDto>(paged.Items.Select(PayrollMapping.Summary).ToList(), paged.Page, paged.PageSize, paged.TotalCount));
    }
}

public enum PayVariance
{
    /// <summary>Within 10% of the previous period's net pay.</summary>
    None,
    /// <summary>No payslip in the previous period (new starter, or the first run in this country).</summary>
    New,
    /// <summary>Net pay moved by more than 10% — look at it before approving.</summary>
    Changed,
}

public sealed record PayslipRowDto(
    Guid Id, Guid WorkerId, string WorkerName, string? Department,
    Money Gross, Money EmployeeContributions, Money IncomeTax, Money OtherDeductions, Money Reimbursements, Money Net, Money EmployerContributions, Money TotalCost,
    int PaidDays, int WorkingDays, bool IsProrated,
    decimal? PreviousNet, decimal? NetChangePercent, PayVariance Variance,
    PaymentStatus? PaymentStatus);

public sealed record PayrollAdjustmentDto(Guid Id, Guid WorkerId, string WorkerName, PayrollAdjustmentKind Kind, Money Amount, string Description);

public sealed record RunWorkerDto(Guid WorkerId, string Name);

public sealed record RunPaymentsDto(int Pending, int Succeeded, int Failed, IReadOnlyList<RunFailedPaymentDto> Failures);

public sealed record RunFailedPaymentDto(Guid PaymentId, string BeneficiaryName, Money Amount, string? FailureCode, string? FailureMessage, int Attempts);

public sealed record RunInvoiceDto(Guid Id, string? Number, ClientInvoiceDisplayStatus Status, Money Total, Money Outstanding, decimal FxRate, string BillingCurrency);

public sealed record PayrollRunDetailDto(
    Guid Id, string CountryCode, string Currency, int Year, int Month, DateOnly PeriodStart, DateOnly PeriodEnd, DateOnly CutOffDate, DateOnly PayDate,
    PayrollRunStatus Status, int EmployeeCount, Money TotalGross, Money TotalNet, Money TotalEmployerContributions, Money TotalCost,
    Money PreviousTotalCost, bool HasPreviousRun,
    DateTimeOffset? CalculatedAt, string? SubmittedBy, Guid? SubmittedByUserId, DateTimeOffset? SubmittedAt, string? ApprovedBy, DateTimeOffset? ApprovedAt, bool FourEyesOverridden,
    string? ReturnedReason, DateTimeOffset? ReturnedAt, DateTimeOffset? PayoutRequestedAt, DateTimeOffset? PaidAt,
    PagedResult<PayslipRowDto> Payslips, IReadOnlyList<PayrollAdjustmentDto> Adjustments, IReadOnlyList<RunWorkerDto> Workers,
    int ProviderInputCount, RunPaymentsDto Payments, RunInvoiceDto? Invoice, uint Version);

public sealed class GetPayrollRun(IAppDb db, ICurrentUser currentUser, TimeProvider clock) : IUseCase
{
    public const decimal VarianceThreshold = 0.10m;

    public async Task<PayrollRunDetailDto> Handle(Guid runId, PageRequest page, CancellationToken ct)
    {
        currentUser.Require(Permissions.PayrollRead);
        var today = clock.Today();
        var run = await db.Set<PayrollRun>().AsNoTracking().FirstOrDefaultAsync(r => r.Id == runId, ct) ?? throw new NotFoundException("Payroll run");

        var payslips = await db.Set<Payslip>().AsNoTracking()
            .Where(p => p.PayrollRunId == run.Id)
            .OrderBy(p => p.WorkerName).ThenBy(p => p.Id)
            .ToPagedAsync(page, ct);
        var workerIdsOnPage = payslips.Items.Select(p => p.WorkerId).ToList();
        var payslipIdsOnPage = payslips.Items.Select(p => p.Id).ToList();

        // Variance: compare with the same person's payslip in the previous month's run for this country.
        var previousPeriod = run.Period.Previous;
        var previousRun = await db.Set<PayrollRun>().AsNoTracking()
            .FirstOrDefaultAsync(r => r.CountryCode == run.CountryCode && r.Year == previousPeriod.Year && r.Month == previousPeriod.Month, ct);
        var previousNet = previousRun is null
            ? []
            : await db.Set<Payslip>().Where(p => p.PayrollRunId == previousRun.Id && workerIdsOnPage.Contains(p.WorkerId))
                .Select(p => new { p.WorkerId, Net = p.Net.Amount }).ToDictionaryAsync(p => p.WorkerId, p => p.Net, ct);

        var paymentStatus = await db.Set<Payment>()
            .Where(p => p.Purpose == PaymentPurpose.Payslip && payslipIdsOnPage.Contains(p.TargetId))
            .Select(p => new { p.TargetId, p.Status }).ToDictionaryAsync(p => p.TargetId, p => p.Status, ct);

        var rows = payslips.Items.Select(p =>
        {
            decimal? previous = previousNet.TryGetValue(p.WorkerId, out var value) ? value : null;
            decimal? change = previous is > 0m ? decimal.Round((p.Net.Amount - previous.Value) / previous.Value * 100m, 1) : null;
            var variance = previous is null ? PayVariance.New
                : previous.Value == p.Net.Amount ? PayVariance.None
                : change is null || Math.Abs(change.Value) > VarianceThreshold * 100m ? PayVariance.Changed
                : PayVariance.None;
            return new PayslipRowDto(p.Id, p.WorkerId, p.WorkerName, p.Department, p.Gross, p.EmployeeContributions, p.IncomeTax, p.OtherDeductions, p.Reimbursements, p.Net, p.EmployerContributions, p.TotalCost,
                p.PaidDays, p.WorkingDays, p.IsProrated, previous, change, variance, paymentStatus.TryGetValue(p.Id, out var status) ? status : null);
        }).ToList();

        var workers = (await PayrollCalculation.LoadEligibleWorkersAsync(db, run, ct)).Take(500).Select(w => new RunWorkerDto(w.Id, w.FullName)).ToList();
        var workerNames = workers.ToDictionary(w => w.WorkerId, w => w.Name);
        var adjustmentRows = await db.Set<PayrollAdjustment>().AsNoTracking().Where(a => a.PayrollRunId == run.Id).OrderBy(a => a.CreatedAt).ThenBy(a => a.Id).Take(500).ToListAsync(ct);
        var missingNames = adjustmentRows.Select(a => a.WorkerId).Where(id => !workerNames.ContainsKey(id)).Distinct().ToList();
        if (missingNames.Count > 0)
        {
            foreach (var w in await db.Set<Worker>().Where(w => missingNames.Contains(w.Id)).Select(w => new { w.Id, w.FirstName, w.LastName }).ToListAsync(ct))
            {
                workerNames[w.Id] = $"{w.FirstName} {w.LastName}";
            }
        }

        var adjustments = adjustmentRows.Select(a => new PayrollAdjustmentDto(a.Id, a.WorkerId, workerNames.GetValueOrDefault(a.WorkerId, "Unknown"), a.Kind, a.Amount, a.Description)).ToList();
        var providerInputs = await db.Set<PayrollRunInput>().CountAsync(i => i.PayrollRunId == run.Id, ct);

        var paymentCounts = await db.Set<Payment>().Where(p => p.PayrollRunId == run.Id).GroupBy(p => p.Status).Select(g => new { Status = g.Key, Count = g.Count() }).ToListAsync(ct);
        var failures = await db.Set<Payment>().AsNoTracking().Where(p => p.PayrollRunId == run.Id && p.Status == PaymentStatus.Failed).OrderBy(p => p.BeneficiaryName).ThenBy(p => p.Id).Take(50).ToListAsync(ct);
        var payments = new RunPaymentsDto(
            paymentCounts.FirstOrDefault(c => c.Status == PaymentStatus.Pending)?.Count ?? 0,
            paymentCounts.FirstOrDefault(c => c.Status == PaymentStatus.Succeeded)?.Count ?? 0,
            paymentCounts.FirstOrDefault(c => c.Status == PaymentStatus.Failed)?.Count ?? 0,
            failures.Select(f => new RunFailedPaymentDto(f.Id, f.BeneficiaryName, f.Amount, f.FailureCode, f.FailureMessage, f.Attempts)).ToList());

        RunInvoiceDto? invoiceDto = null;
        if (run.ClientInvoiceId is { } invoiceId && await db.Set<ClientInvoice>().AsNoTracking().FirstOrDefaultAsync(i => i.Id == invoiceId, ct) is { } invoice)
        {
            invoiceDto = new RunInvoiceDto(invoice.Id, invoice.Number, BillingMapping.Display(invoice, today), invoice.Total, invoice.Outstanding, run.BillingFxRate ?? 1m, run.BillingCurrency ?? invoice.Currency);
        }

        var userIds = new[] { run.SubmittedByUserId, run.ApprovedByUserId }.Where(id => id is not null).Select(id => id!.Value).Distinct().ToList();
        var userNames = userIds.Count == 0 ? [] : await db.Set<User>().Where(u => userIds.Contains(u.Id)).ToDictionaryAsync(u => u.Id, u => u.FullName, ct);

        return new PayrollRunDetailDto(
            run.Id, run.CountryCode, run.Currency, run.Year, run.Month, run.PeriodStart, run.PeriodEnd, PayrollCalendar.CutOffDate(run.Period), run.PayDate,
            run.Status, run.EmployeeCount, run.TotalGross, run.TotalNet, run.TotalEmployerContributions, run.TotalCost,
            previousRun?.TotalCost ?? Money.Zero(run.Currency), previousRun is not null,
            run.CalculatedAt, Name(run.SubmittedByUserId), run.SubmittedByUserId, run.SubmittedAt, Name(run.ApprovedByUserId), run.ApprovedAt, run.FourEyesOverridden,
            run.ReturnedReason, run.ReturnedAt, run.PayoutRequestedAt, run.PaidAt,
            new PagedResult<PayslipRowDto>(rows, payslips.Page, payslips.PageSize, payslips.TotalCount),
            adjustments, workers, providerInputs, payments, invoiceDto, run.Version);

        string? Name(Guid? userId) => userId is { } id ? userNames.GetValueOrDefault(id, "Unknown user") : null;
    }
}

internal static class PayrollMapping
{
    public static PayrollRunSummaryDto Summary(PayrollRun r) =>
        new(r.Id, r.CountryCode, r.Currency, r.Year, r.Month, r.Status, r.EmployeeCount, r.TotalGross, r.TotalNet, r.TotalCost, r.PayDate, r.Version);

    public static async Task<PayrollRun> LoadRunAsync(IAppDb db, Guid runId, CancellationToken ct) =>
        await db.Set<PayrollRun>().FirstOrDefaultAsync(r => r.Id == runId, ct) ?? throw new NotFoundException("Payroll run");

    public const string RaceMessage = "Someone else changed this payroll run at the same time. Reload the page and try again.";
}

// ─────────────────────────────────────────────────────────────────────────────
// Commands
// ─────────────────────────────────────────────────────────────────────────────

public sealed record CreatePayrollRunCommand(string CountryCode, int Year, int Month);

public sealed class CreatePayrollRun(IAppDb db, ICurrentUser currentUser, IAuditLog audit, TimeProvider clock) : IUseCase
{
    public async Task<Guid> Handle(CreatePayrollRunCommand command, CancellationToken ct)
    {
        currentUser.Require(Permissions.PayrollManage);
        var current = PayPeriod.Containing(clock.Today());
        var country = CountryCatalog.Find(command.CountryCode);
        var validPeriod = command.Year is >= 2000 and <= 2100 && command.Month is >= 1 and <= 12;
        var validator = new Validator()
            .Must(country is { EorSupported: true }, "countryCode", "Choose a country where Waypoint runs payroll.")
            .Must(validPeriod, "month", "Choose a valid month.");
        if (validPeriod)
        {
            var index = new PayPeriod(command.Year, command.Month).Index;
            validator
                .Must(index <= current.Index + 1, "month", "A run can be started at most one month ahead.")
                .Must(index >= current.Index - 12, "month", "A run cannot be started for a period more than a year ago.");
        }

        validator.ThrowIfInvalid();

        var period = new PayPeriod(command.Year, command.Month);
        if (await db.Set<PayrollRun>().AnyAsync(r => r.CountryCode == country!.Code && r.Year == period.Year && r.Month == period.Month, ct))
        {
            throw new ConflictException($"There is already a payroll run for {country!.Name}, {period.Label}.");
        }

        var run = PayrollRun.Create(currentUser.OrganizationId, country!, period);
        db.Set<PayrollRun>().Add(run);
        audit.Record("payroll_run.created", nameof(PayrollRun), run.Id, $"Started payroll for {country!.Name}, {period.Label}");
        // The unique index (organization, country, year, month) decides if two people click at the same moment.
        await db.SaveOrConflictAsync($"There is already a payroll run for {country.Name}, {period.Label}.", ct);
        return run.Id;
    }
}

public sealed record RunVersionCommand(Guid RunId, uint? ExpectedVersion = null);

public sealed class CalculatePayrollRun(IAppDb db, ICurrentUser currentUser, PayrollCalculation calculation, IAuditLog audit, TimeProvider clock) : IUseCase
{
    public Task<PayrollCalculationOutcome> Handle(RunVersionCommand command, CancellationToken ct)
    {
        currentUser.Require(Permissions.PayrollManage);

        // Calculation, adding and removing adjustments all lock the run first. Adjusting a DRAFT run writes only the
        // adjustment row, so the run's Version token cannot see it; without the lock a bonus removed while someone
        // clicked Calculate could still be paid (review finding F3, journal chapter 91).
        return db.InTransactionAsync(async () =>
        {
            await db.LockForUpdateAsync<PayrollRun>(command.RunId, ct);
            var run = await PayrollMapping.LoadRunAsync(db, command.RunId, ct);
            PayDb.EnsureVersion(run.Version, command.ExpectedVersion, "This payroll run");
            var outcome = await calculation.CalculateAsync(run, clock.Today(), clock.GetUtcNow(), ct);
            audit.Record("payroll_run.calculated", nameof(PayrollRun), run.Id, $"Calculated {outcome.EmployeeCount} payslips, total cost {run.TotalCost}", new { outcome.EmployeeCount, totalCost = run.TotalCost.Amount, run.Currency });
            // Kept as a second line of defence: the Version token and the payslip unique index.
            await db.SaveOrConflictAsync(PayrollMapping.RaceMessage, ct);
            return outcome;
        }, ct);
    }
}

public sealed record AddPayrollAdjustmentCommand(Guid RunId, Guid? WorkerId, PayrollAdjustmentKind Kind, decimal? Amount, string Description);

/// <summary>Adds a manual bonus/allowance/deduction/reimbursement. The run drops back to draft: its payslips are now stale.</summary>
public sealed class AddPayrollAdjustment(IAppDb db, ICurrentUser currentUser, IAuditLog audit, TimeProvider clock) : IUseCase
{
    public Task<Guid> Handle(AddPayrollAdjustmentCommand command, CancellationToken ct)
    {
        currentUser.Require(Permissions.PayrollManage);
        return db.InTransactionAsync(async () =>
        {
            await db.LockForUpdateAsync<PayrollRun>(command.RunId, ct); // see CalculatePayrollRun
            return await AddLockedAsync(command, ct);
        }, ct);
    }

    private async Task<Guid> AddLockedAsync(AddPayrollAdjustmentCommand command, CancellationToken ct)
    {
        var run = await PayrollMapping.LoadRunAsync(db, command.RunId, ct);
        run.EnsureInputsEditable();

        new Validator()
            .Must(command.WorkerId is not null, "workerId", "Choose the employee.")
            .Must(Enum.IsDefined(command.Kind), "kind", "Choose the type of adjustment.")
            .Must(command.Amount is > 0m, "amount", "Enter an amount greater than zero.")
            .Must(command.Amount is null || command.Amount <= 100_000_000_000m, "amount", "That amount is implausibly large.")
            .Must(command.Amount is null || PayParsing.FitsCurrency(command.Amount.Value, run.Currency), "amount", $"{run.Currency} amounts cannot have that many decimal places.")
            .Required(command.Description, "description", "Description", 200)
            .ThrowIfInvalid();

        var worker = await db.Set<Worker>().FirstOrDefaultAsync(w => w.Id == command.WorkerId, ct) ?? throw new NotFoundException("Worker");
        if (worker.Type != WorkerType.EorEmployee || worker.CountryCode != run.CountryCode || !worker.IsEngagedDuring(run.PeriodStart, run.PeriodEnd))
        {
            throw new ValidationException(new Dictionary<string, string[]> { ["workerId"] = [$"{worker.FullName} is not paid in this run."] });
        }

        var adjustment = PayrollAdjustment.Create(run, worker.Id, command.Kind, new Money(command.Amount!.Value, run.Currency), command.Description, currentUser.UserId);
        db.Set<PayrollAdjustment>().Add(adjustment);
        if (run.Status == PayrollRunStatus.Calculated)
        {
            run.Invalidate("An adjustment was added after the last calculation.", clock.GetUtcNow());
        }

        audit.Record("payroll_adjustment.added", nameof(PayrollRun), run.Id, $"{command.Kind} of {adjustment.Amount} for {worker.FullName}: {adjustment.Description}", new { adjustment.Id, worker = worker.Id, command.Kind, amount = adjustment.Amount.Amount });
        await db.SaveChangesAsync(ct);
        return adjustment.Id;
    }
}

public sealed class RemovePayrollAdjustment(IAppDb db, ICurrentUser currentUser, IAuditLog audit, TimeProvider clock) : IUseCase
{
    public Task Handle(Guid runId, Guid adjustmentId, CancellationToken ct)
    {
        currentUser.Require(Permissions.PayrollManage);
        return db.InTransactionAsync(async () =>
        {
            await db.LockForUpdateAsync<PayrollRun>(runId, ct); // see CalculatePayrollRun
            await RemoveLockedAsync(runId, adjustmentId, ct);
            return true;
        }, ct);
    }

    private async Task RemoveLockedAsync(Guid runId, Guid adjustmentId, CancellationToken ct)
    {
        var run = await PayrollMapping.LoadRunAsync(db, runId, ct);
        var adjustment = await db.Set<PayrollAdjustment>().FirstOrDefaultAsync(a => a.Id == adjustmentId && a.PayrollRunId == run.Id, ct) ?? throw new NotFoundException("Adjustment");
        run.EnsureInputsEditable();
        db.Set<PayrollAdjustment>().Remove(adjustment);
        if (run.Status == PayrollRunStatus.Calculated)
        {
            run.Invalidate("An adjustment was removed after the last calculation.", clock.GetUtcNow());
        }

        audit.Record("payroll_adjustment.removed", nameof(PayrollRun), run.Id, $"Removed {adjustment.Kind} of {adjustment.Amount}: {adjustment.Description}");
        await db.SaveChangesAsync(ct);
    }
}

public sealed class SubmitPayrollRun(IAppDb db, ICurrentUser currentUser, PayrollCalculation calculation, PayrollInputCollector collector, IAuditLog audit, INotifier notifier, TimeProvider clock) : IUseCase
{
    public async Task Handle(RunVersionCommand command, CancellationToken ct)
    {
        currentUser.Require(Permissions.PayrollManage);
        // Four-eyes needs two identifiable people, so an API key (no user) can prepare a run but not submit or approve it.
        var userId = currentUser.RequireUserId();
        var run = await PayrollMapping.LoadRunAsync(db, command.RunId, ct);
        PayDb.EnsureVersion(run.Version, command.ExpectedVersion, "This payroll run");
        var payslips = await db.Set<Payslip>().AsNoTracking().Where(p => p.PayrollRunId == run.Id).ToListAsync(ct);
        if (run.Status == PayrollRunStatus.Calculated)
        {
            await calculation.EnsureWorkforceUnchangedAsync(run, payslips, ct);
            await collector.EnsureSnapshotStillValidAsync(run, await db.Set<PayrollRunInput>().AsNoTracking().Where(i => i.PayrollRunId == run.Id).ToListAsync(ct), ct);
        }

        run.Submit(userId, payslips.Any(p => p.Net.Amount < 0m), clock.GetUtcNow());
        audit.Record("payroll_run.submitted", nameof(PayrollRun), run.Id, $"Submitted {CountryCatalog.Get(run.CountryCode).Name} {run.Period.Label} for approval ({run.TotalCost})");
        await notifier.NotifyPermissionAsync(Permissions.PayrollApprove, "Payroll waiting for approval",
            $"{CountryCatalog.Get(run.CountryCode).Name}, {run.Period.Label}: {run.EmployeeCount} employees, {run.TotalCost}. Submitted by {currentUser.DisplayName}.", $"/payroll/runs/{run.Id}", ct);
        await db.SaveChangesAsync(ct);
    }
}

public sealed record RejectPayrollRunCommand(Guid RunId, string Reason, uint? ExpectedVersion = null);

public sealed class RejectPayrollRun(IAppDb db, ICurrentUser currentUser, IAuditLog audit, INotifier notifier, TimeProvider clock) : IUseCase
{
    public async Task Handle(RejectPayrollRunCommand command, CancellationToken ct)
    {
        currentUser.Require(Permissions.PayrollApprove);
        var run = await PayrollMapping.LoadRunAsync(db, command.RunId, ct);
        PayDb.EnsureVersion(run.Version, command.ExpectedVersion, "This payroll run");
        new Validator().Required(command.Reason, "reason", "Reason", 500).ThrowIfInvalid();
        var submitter = run.SubmittedByUserId;
        run.Reject(command.Reason, clock.GetUtcNow());
        audit.Record("payroll_run.rejected", nameof(PayrollRun), run.Id, $"Rejected {CountryCatalog.Get(run.CountryCode).Name} {run.Period.Label}: {run.ReturnedReason}");
        if (submitter is { } userId)
        {
            await notifier.NotifyUserAsync(userId, "Payroll run sent back", $"{CountryCatalog.Get(run.CountryCode).Name}, {run.Period.Label} was rejected by {currentUser.DisplayName}: {run.ReturnedReason}", $"/payroll/runs/{run.Id}", ct);
        }

        await db.SaveChangesAsync(ct);
    }
}

public sealed record ApprovedPayrollRun(Guid RunId, Guid ClientInvoiceId, string InvoiceNumber);

/// <summary>
/// The point of no return, and therefore ONE transaction: the run becomes approved, its payslips become final,
/// every provider is told which inputs were paid, and the client's funding invoice is numbered and issued —
/// all of it, or none of it.
/// </summary>
public sealed class ApprovePayrollRun(
    IAppDb db, ICurrentUser currentUser, PayrollCalculation calculation, PayrollInputCollector collector, ClientBilling billing,
    IAuditLog audit, INotifier notifier, TimeProvider clock) : IUseCase
{
    public Task<ApprovedPayrollRun> Handle(RunVersionCommand command, CancellationToken ct)
    {
        currentUser.Require(Permissions.PayrollApprove);
        var userId = currentUser.RequireUserId();
        var now = clock.GetUtcNow();
        var today = clock.Today();

        return db.InTransactionAsync(async () =>
        {
            var run = await PayrollMapping.LoadRunAsync(db, command.RunId, ct);
            // "Approve what I reviewed": if the run was recalculated after the approver opened the page, stop.
            PayDb.EnsureVersion(run.Version, command.ExpectedVersion, "This payroll run");
            var payslips = await db.Set<Payslip>().Where(p => p.PayrollRunId == run.Id).ToListAsync(ct);
            var inputs = await db.Set<PayrollRunInput>().Where(i => i.PayrollRunId == run.Id).ToListAsync(ct);

            run.Approve(userId, currentUser.Role == OrgRole.Owner, now);
            await calculation.EnsureWorkforceUnchangedAsync(run, payslips, ct);
            await collector.EnsureSnapshotStillValidAsync(run, inputs, ct);

            payslips.ForEach(p => p.FinalizeSnapshot(now));
            await collector.MarkIncludedAsync(run, inputs, ct);
            var invoice = await billing.IssueForRunAsync(run, today, now, ct);

            var country = CountryCatalog.Get(run.CountryCode).Name;
            audit.Record("payroll_run.approved", nameof(PayrollRun), run.Id,
                $"Approved {country} {run.Period.Label}: {run.EmployeeCount} payslips, {run.TotalCost}; invoiced as {invoice.Number}" + (run.FourEyesOverridden ? " (owner approved own submission)" : ""),
                new { run.EmployeeCount, totalCost = run.TotalCost.Amount, run.Currency, invoice = invoice.Number, fxRate = run.BillingFxRate, run.FourEyesOverridden });
            if (run.SubmittedByUserId is { } submitter && submitter != userId)
            {
                await notifier.NotifyUserAsync(submitter, "Payroll approved", $"{country}, {run.Period.Label} was approved by {currentUser.DisplayName}.", $"/payroll/runs/{run.Id}", ct);
            }

            await notifier.NotifyPermissionAsync(Permissions.BillingRead, $"Invoice {invoice.Number} issued", $"{invoice.Title}: {invoice.Total}, due {PayText.Date(invoice.DueDate!.Value)}. Payroll is paid out once it is funded.", $"/billing/invoices/{invoice.Id}", ct);

            var workerIds = payslips.Select(p => p.WorkerId).ToList();
            var logins = await db.Set<Worker>().Where(w => workerIds.Contains(w.Id) && w.UserId != null).Select(w => new { w.Id, UserId = w.UserId!.Value }).ToListAsync(ct);
            foreach (var payslip in payslips)
            {
                if (logins.FirstOrDefault(l => l.Id == payslip.WorkerId) is { } login)
                {
                    await notifier.NotifyUserAsync(login.UserId, "Your payslip is ready", $"Your payslip for {run.Period.Label} is available. Pay day is {PayText.Date(run.PayDate)}.", $"/me/pay/payslips/{payslip.Id}", ct);
                }
            }

            // One invoice per run is also a unique index: two approvals racing past the status check cannot both commit.
            await db.SaveOrConflictAsync(PayrollMapping.RaceMessage, ct);
            return new ApprovedPayrollRun(run.Id, invoice.Id, invoice.Number!);
        }, ct);
    }
}
