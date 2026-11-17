using Microsoft.EntityFrameworkCore;
using Waypoint.Application.Abstractions;
using Waypoint.Domain.Countries;
using Waypoint.Domain.Identity;
using Waypoint.Domain.Pay;
using Waypoint.Domain.Workforce;

namespace Waypoint.Application.Pay;

/// <summary>
/// Reacts to a worker leaving (<c>worker.offboarding_started</c>, <c>worker.ended</c> — raised by the People module,
/// delivered through the outbox; we never reference that module).
///
/// The calculation itself needs no help: eligibility is <see cref="Worker.IsEngagedDuring"/> and proration reads the
/// end date, so the leaver's last payslip is prorated and later runs skip them automatically. What an EVENT adds:
/// - open runs that were calculated BEFORE the end date was known are stale → send them back to draft now;
/// - a run that was already approved cannot change → tell payroll there may be an overpayment to recover;
/// - payroll gets a heads-up that a final pay is coming.
/// Idempotent through <see cref="PayEventReceipt"/>: a redelivered event does nothing.
/// </summary>
public sealed class FinalPayHandler(IAppDb db, ITenantContext tenant, INotifier notifier, IAuditLog audit, TimeProvider clock) : IOutboxSubscriber
{
    private const string HandlerName = "final_pay";

    private sealed record WorkerLeavingPayload(Guid WorkerId, DateOnly EndDate);

    public bool Handles(string eventType) => eventType is "worker.offboarding_started" or "worker.ended";

    public async Task HandleAsync(OutboxEnvelope envelope, CancellationToken ct)
    {
        if (tenant.OrganizationId is not { } organizationId
            || await db.Set<PayEventReceipt>().AnyAsync(r => r.MessageId == envelope.MessageId && r.Handler == HandlerName, ct))
        {
            return;
        }

        var now = clock.GetUtcNow();
        db.Set<PayEventReceipt>().Add(PayEventReceipt.Create(organizationId, envelope.MessageId, HandlerName, now));

        var payload = envelope.Payload<WorkerLeavingPayload>();
        var worker = await db.Set<Worker>().AsNoTracking().FirstOrDefaultAsync(w => w.Id == payload.WorkerId, ct);
        if (worker is null || worker.Type != WorkerType.EorEmployee)
        {
            return; // contractors are paid per invoice; there is no payroll to adjust
        }

        var endDate = payload.EndDate;
        var finalPeriod = PayPeriod.Containing(endDate);
        var country = CountryCatalog.Find(worker.CountryCode)?.Name ?? worker.CountryCode;
        var runs = await db.Set<PayrollRun>()
            .Where(r => r.CountryCode == worker.CountryCode && r.PeriodEnd >= finalPeriod.Start)
            .OrderBy(r => r.Year).ThenBy(r => r.Month)
            .ToListAsync(ct);

        // How many days each existing payslip SHOULD cover now that the end date is known (0 = should not exist).
        var runIds = runs.Select(r => r.Id).ToList();
        var payslips = runIds.Count == 0
            ? []
            : await db.Set<Payslip>().AsNoTracking().Where(p => p.WorkerId == worker.Id && runIds.Contains(p.PayrollRunId)).ToListAsync(ct);
        int ExpectedDays(Payslip payslip)
        {
            var from = worker.StartDate is { } start && start > payslip.PeriodStart ? start : payslip.PeriodStart;
            var to = endDate < payslip.PeriodEnd ? endDate : payslip.PeriodEnd;
            return PayrollCalendar.WorkingDaysBetween(from, to);
        }

        // Open runs whose payslip for this person no longer matches are stale. (A run that was already recalculated
        // with the end date — the usual case when "worker.ended" follows "worker.offboarding_started" — is left alone.)
        var invalidated = 0;
        foreach (var run in runs.Where(r => r.Status is PayrollRunStatus.Calculated or PayrollRunStatus.PendingApproval))
        {
            if (payslips.FirstOrDefault(p => p.PayrollRunId == run.Id) is not { } payslip || payslip.PaidDays == ExpectedDays(payslip))
            {
                continue;
            }

            run.Invalidate($"{worker.FullName}'s last working day is {PayText.Date(endDate)}. Recalculate so their final pay is prorated.", now);
            audit.Record("payroll_run.invalidated", nameof(PayrollRun), run.Id, $"Sent back to draft: {worker.FullName} leaves on {PayText.Date(endDate)}");
            invalidated++;
        }

        // Approved runs are immutable. If one of them paid the leaver for days after their end date, a person has to decide how to recover it.
        var finalRunIds = runs.Where(r => r.IsFinal).Select(r => r.Id).ToHashSet();
        var overpaid = payslips.Where(p => finalRunIds.Contains(p.PayrollRunId) && p.PaidDays > ExpectedDays(p)).ToList();

        if (envelope.EventType == "worker.offboarding_started")
        {
            var days = PayrollCalendar.WorkingDaysBetween(worker.StartDate is { } s && s > finalPeriod.Start ? s : finalPeriod.Start, endDate);
            await notifier.NotifyPermissionAsync(Permissions.PayrollManage, $"Final pay: {worker.FullName}",
                $"{worker.FullName} ({country}) leaves on {PayText.Date(endDate)}. Their {finalPeriod.Label} payslip will be prorated to {days} of {finalPeriod.WorkingDays} working days, and they drop off payroll afterwards."
                + (invalidated > 0 ? $" {invalidated} open run(s) were sent back to draft and need recalculating." : ""),
                "/payroll", ct);
        }
        else if (invalidated > 0)
        {
            await notifier.NotifyPermissionAsync(Permissions.PayrollManage, $"Payroll needs recalculating: {worker.FullName} has left",
                $"{invalidated} open run(s) for {country} were sent back to draft.", "/payroll", ct);
        }

        foreach (var payslip in overpaid)
        {
            var period = new PayPeriod(payslip.Year, payslip.Month);
            await notifier.NotifyPermissionAsync(Permissions.PayrollManage, $"Possible overpayment: {worker.FullName}",
                $"The approved {period.Label} payslip paid {worker.FullName} for {payslip.PaidDays} working days, but their last day is now {PayText.Date(endDate)}. Approved payslips cannot change: recover the difference with a deduction or outside payroll.",
                $"/payroll/payslips/{payslip.Id}", ct);
            audit.Record("payslip.overpayment_flagged", nameof(Payslip), payslip.Id, $"{worker.FullName} was paid for {payslip.PaidDays} days in {period.Label} but leaves on {PayText.Date(endDate)}");
        }
    }
}
