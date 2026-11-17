using Microsoft.EntityFrameworkCore;
using Waypoint.Application.Abstractions;
using Waypoint.Domain.Common;
using Waypoint.Domain.Identity;
using Waypoint.Domain.Pay;
using Waypoint.Domain.Workforce;

namespace Waypoint.Application.Pay;

/// <summary>
/// Pay's numbers and to-dos on /dashboard and /me. Every figure is permission-checked here: the dashboard page
/// itself only requires "staff", so a contributor must never assume its reader may see payroll.
/// </summary>
public sealed class PayDashboardContributor(IAppDb db, ICurrentUser currentUser, TimeProvider clock) : IDashboardContributor
{
    public Task<DashboardContribution> GetAsync(DashboardAudience audience, CancellationToken ct) =>
        audience == DashboardAudience.Worker ? ForWorkerAsync(ct) : ForOrganizationAsync(ct);

    private async Task<DashboardContribution> ForOrganizationAsync(CancellationToken ct)
    {
        var stats = new List<DashboardStat>();
        var actions = new List<DashboardAction>();
        var today = clock.Today();
        var current = PayPeriod.Containing(today);

        if (currentUser.Can(Permissions.PayrollRead))
        {
            var cutOff = PayrollCalendar.CutOffDate(current);
            var next = cutOff >= today ? current : current.Next;
            stats.Add(new DashboardStat("Next payroll cut-off", PayText.Date(PayrollCalendar.CutOffDate(next)), $"{next.Label} · pay day {PayText.Date(PayrollCalendar.PayDate(next))}", "/payroll", 200));

            var lastFinal = await db.Set<PayrollRun>()
                .Where(r => (r.Status == PayrollRunStatus.Approved || r.Status == PayrollRunStatus.Paid) && r.BillingCurrency != null)
                .OrderByDescending(r => r.Year).ThenByDescending(r => r.Month)
                .Select(r => new { r.Year, r.Month })
                .FirstOrDefaultAsync(ct);
            if (lastFinal is not null)
            {
                var runs = await db.Set<PayrollRun>().AsNoTracking()
                    .Where(r => r.Year == lastFinal.Year && r.Month == lastFinal.Month && (r.Status == PayrollRunStatus.Approved || r.Status == PayrollRunStatus.Paid) && r.BillingCurrency != null)
                    .ToListAsync(ct);
                // Runs of one month can only be added up in a common currency, using the rate each run captured.
                var currency = runs[0].BillingCurrency!;
                var total = Money.Sum(runs.Where(r => r.BillingCurrency == currency).Select(r => r.TotalCost.ConvertTo(currency, r.BillingFxRate!.Value)), currency);
                var employees = runs.Sum(r => r.EmployeeCount);
                stats.Add(new DashboardStat("Payroll cost", total.ToString(), $"{new PayPeriod(lastFinal.Year, lastFinal.Month).Label} · {employees} employee{(employees == 1 ? "" : "s")} in {runs.Count} {(runs.Count == 1 ? "country" : "countries")}", "/payroll/reports", 210));
            }
        }

        if (currentUser.Can(Permissions.PayrollApprove))
        {
            var userId = currentUser.UserId;
            var isOwner = currentUser.Role == OrgRole.Owner;
            // Four-eyes: do not nag people about runs they cannot approve themselves.
            var awaiting = await db.Set<PayrollRun>().CountAsync(r => r.Status == PayrollRunStatus.PendingApproval && (isOwner || r.SubmittedByUserId != userId), ct);
            actions.Add(new DashboardAction("Payroll runs waiting for your approval", "/payroll", awaiting, 200));
            var failedPayroll = await db.Set<Payment>().CountAsync(p => p.Purpose == PaymentPurpose.Payslip && p.Status == PaymentStatus.Failed, ct);
            actions.Add(new DashboardAction("Failed salary payments to retry", "/payroll", failedPayroll, 205));
        }

        if (currentUser.Can(Permissions.PayrollManage))
        {
            var returned = await db.Set<PayrollRun>().CountAsync(r => r.Status == PayrollRunStatus.Draft && r.ReturnedReason != null, ct);
            actions.Add(new DashboardAction("Payroll runs sent back to draft", "/payroll", returned, 201));
        }

        if (currentUser.Can(Permissions.ContractorInvoicesApprove))
        {
            var toReview = await db.Set<ContractorInvoice>().VisibleTo(currentUser, db).CountAsync(i => i.Status == ContractorInvoiceStatus.Submitted, ct);
            actions.Add(new DashboardAction("Contractor invoices to review", "/contractor-invoices?status=Submitted", toReview, 220));
        }

        if (currentUser.Can(Permissions.ContractorInvoicesPay))
        {
            var pendingKeys = db.Set<Payment>().Where(p => p.Purpose == PaymentPurpose.ContractorInvoice && p.Status == PaymentStatus.Pending).Select(p => p.TargetId);
            var toPay = await db.Set<ContractorInvoice>().CountAsync(i => i.Status == ContractorInvoiceStatus.Approved && !pendingKeys.Contains(i.Id), ct);
            actions.Add(new DashboardAction("Approved contractor invoices to pay", "/contractor-invoices?status=Approved", toPay, 221));
        }

        if (currentUser.Can(Permissions.BillingRead))
        {
            var open = await db.Set<ClientInvoice>()
                .Where(i => i.Kind == ClientInvoiceKind.Invoice && i.Status == ClientInvoiceStatus.Issued)
                .GroupBy(i => i.Currency)
                .Select(g => new { Currency = g.Key, Amount = g.Sum(i => i.Total.Amount - i.AmountPaid.Amount - i.AmountCredited.Amount), Count = g.Count() })
                .OrderByDescending(g => g.Count)
                .ToListAsync(ct);
            if (open.Count > 0)
            {
                stats.Add(new DashboardStat("Invoices outstanding", new Money(open[0].Amount, open[0].Currency).ToString(), $"{open[0].Count} open invoice{(open[0].Count == 1 ? "" : "s")} from Waypoint", "/billing?status=issued", 230));
            }

            var overdue = await db.Set<ClientInvoice>().CountAsync(i => i.Kind == ClientInvoiceKind.Invoice && i.Status == ClientInvoiceStatus.Issued && i.DueDate < today, ct);
            actions.Add(new DashboardAction("Overdue invoices from Waypoint", "/billing?status=overdue", overdue, 230));
        }

        return new DashboardContribution(stats, actions);
    }

    private async Task<DashboardContribution> ForWorkerAsync(CancellationToken ct)
    {
        if (currentUser.WorkerId is not { } workerId)
        {
            return DashboardContribution.Empty;
        }

        var type = await db.Set<Worker>().Where(w => w.Id == workerId).Select(w => (WorkerType?)w.Type).FirstOrDefaultAsync(ct);
        var stats = new List<DashboardStat>();
        var actions = new List<DashboardAction>();
        if (type == WorkerType.EorEmployee)
        {
            var latest = await db.Set<Payslip>().AsNoTracking().Where(p => p.WorkerId == workerId && p.IsFinal)
                .OrderByDescending(p => p.Year).ThenByDescending(p => p.Month).FirstOrDefaultAsync(ct);
            if (latest is not null)
            {
                stats.Add(new DashboardStat("Latest net pay", latest.Net.ToString(), $"{new PayPeriod(latest.Year, latest.Month).Label} · pay day {PayText.Date(latest.PayDate)}", $"/me/pay/payslips/{latest.Id}", 200));
            }
            else
            {
                stats.Add(new DashboardStat("Next pay day", PayText.Date(PayrollCalendar.PayDate(PayPeriod.Containing(clock.Today()))), "Your first payslip appears here once payroll is approved", "/me/pay", 200));
            }
        }
        else if (type == WorkerType.Contractor)
        {
            var counts = await db.Set<ContractorInvoice>().Where(i => i.WorkerId == workerId).GroupBy(i => i.Status).Select(g => new { g.Key, Count = g.Count() }).ToListAsync(ct);
            int Count(ContractorInvoiceStatus status) => counts.FirstOrDefault(c => c.Key == status)?.Count ?? 0;
            stats.Add(new DashboardStat("Invoices in progress", (Count(ContractorInvoiceStatus.Submitted) + Count(ContractorInvoiceStatus.Approved)).ToString(System.Globalization.CultureInfo.InvariantCulture), "Submitted or approved, not yet paid", "/me/pay", 200));
            var lastPaid = await db.Set<ContractorInvoice>().AsNoTracking().Where(i => i.WorkerId == workerId && i.Status == ContractorInvoiceStatus.Paid)
                .OrderByDescending(i => i.PaidAt).FirstOrDefaultAsync(ct);
            if (lastPaid is not null)
            {
                stats.Add(new DashboardStat("Last payment", lastPaid.Total.ToString(), $"Invoice {lastPaid.InvoiceNumber} · paid {PayText.Date(DateOnly.FromDateTime(lastPaid.PaidAt!.Value.UtcDateTime))}", $"/me/pay/invoices/{lastPaid.Id}", 201));
            }

            // A rejection is only a to-do until the contractor has submitted something newer.
            var latestSubmission = await db.Set<ContractorInvoice>().Where(i => i.WorkerId == workerId).MaxAsync(i => (DateTimeOffset?)i.SubmittedAt, ct);
            var openRejections = await db.Set<ContractorInvoice>().CountAsync(i => i.WorkerId == workerId && i.Status == ContractorInvoiceStatus.Rejected && i.SubmittedAt == latestSubmission, ct);
            actions.Add(new DashboardAction("Your last invoice was rejected — correct and resubmit it", "/me/pay", openRejections, 200));
        }

        return new DashboardContribution(stats, actions);
    }
}
