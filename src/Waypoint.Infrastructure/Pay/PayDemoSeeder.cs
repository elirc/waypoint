using Microsoft.EntityFrameworkCore;
using Waypoint.Application.Abstractions;
using Waypoint.Application.Pay;
using Waypoint.Domain.Common;
using Waypoint.Domain.Countries;
using Waypoint.Domain.Pay;
using Waypoint.Domain.Platform;
using Waypoint.Domain.Workforce;

namespace Waypoint.Infrastructure.Pay;

/// <summary>
/// Demo data for every Pay screen, built with the SAME domain methods and application services the UI uses
/// (no hand-written totals), and relative to today's date so the demo never looks stale:
///   two months ago  — every country run, approved, funded and paid
///   last month      — the same, except Nigeria (approved, client has not funded it yet) and India (one payment failed)
///   this month      — Germany waiting for approval, United Kingdom calculated, Japan in draft, France sent back
/// plus contractor invoices in every status and a dated FX table.
/// </summary>
public sealed class PayDemoSeeder(IAppDb db, PayrollCalculation calculation, ClientBilling billing, INotifier notifier, TimeProvider clock) : IDemoSeeder
{
    private static readonly string[] Countries = ["GB", "DE", "JP", "IN", "NG", "FR"];

    public int Order => 200;

    // One transaction: invoice numbers may only be allocated inside one, and a half-seeded demo is worse than none.
    public Task SeedAsync(DemoSeedContext context, CancellationToken ct) => db.InTransactionAsync(async () =>
    {
        await SeedCoreAsync(context, ct);
        return true;
    }, ct);

    private async Task SeedCoreAsync(DemoSeedContext context, CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        var today = DateOnly.FromDateTime(now.UtcDateTime);
        var current = PayPeriod.Containing(today);
        var lastMonth = current.Previous;
        var twoMonthsAgo = lastMonth.Previous;
        var organizationId = context.OrganizationId;
        var owner = context.OwnerUserId;
        var finance = context.Ids.GetValueOrDefault("user:finance@acme.test", owner);
        var managerUser = context.Ids.GetValueOrDefault("user:emily.clarke@acme.test", owner);

        Guid? WorkerId(string email) => context.Ids.TryGetValue($"worker:{email}", out var id) ? id : null;

        // ── FX: a new rate on the first of each month, so documents visibly keep the rate of their own month ──
        var rates = new (string Currency, decimal[] ByMonth)[]
        {
            ("EUR", [1.0712m, 1.0835m, 1.0790m]),
            ("GBP", [1.2610m, 1.2745m, 1.2688m]),
            ("JPY", [0.00652m, 0.00661m, 0.00657m]),
            ("INR", [0.01191m, 0.01189m, 0.01186m]),
            ("NGN", [0.000655m, 0.000649m, 0.000642m]),
        };
        var months = new[] { twoMonthsAgo, lastMonth, current };
        foreach (var (currency, byMonth) in rates)
        {
            for (var i = 0; i < months.Length; i++)
            {
                db.Set<FxRate>().Add(FxRate.Create(organizationId, currency, "USD", byMonth[i], months[i].Start, $"Monthly treasury rate, {months[i].Label}", finance));
            }
        }

        await db.SaveChangesAsync(ct);

        // ── Contractor invoices paid two months ago: they ride along on that month's first payroll invoice ──
        var sofia = await LoadWorkerAsync(WorkerId("sofia.marin@acme.test"), ct);
        var mateo = await LoadWorkerAsync(WorkerId("mateo.silva@acme.test"), ct);
        if (sofia is not null)
        {
            Paid(sofia, Number("SM", twoMonthsAgo), twoMonthsAgo, [new($"Brand design retainer — {twoMonthsAgo.Label}", 1m, sofia.Compensation.Amount)],
                At(twoMonthsAgo.End.AddDays(-5), 9), finance, "Farid Haddad", At(twoMonthsAgo.End.AddDays(-4), 14), At(twoMonthsAgo.End.AddDays(-2), 10), finance);
        }

        if (mateo is not null)
        {
            Paid(mateo, Number("MS", twoMonthsAgo), twoMonthsAgo, [new("Mobile app — sprint 21", 64m, mateo.Compensation.Amount), new("Release hardening and bug fixes", 18.5m, mateo.Compensation.Amount)],
                At(twoMonthsAgo.End.AddDays(-4), 16), managerUser, "Emily Clarke", At(twoMonthsAgo.End.AddDays(-3), 9), At(twoMonthsAgo.End.AddDays(-1), 10), finance);
        }

        await db.SaveChangesAsync(ct);

        // ── Two months ago: everything ran, was funded and paid ──
        foreach (var country in Countries)
        {
            var run = await CreateRunAsync(organizationId, country, twoMonthsAgo, finance, [], ct);
            await CalculateAsync(run, Day(twoMonthsAgo, 21), ct);
            var invoice = await ApproveAsync(run, Day(twoMonthsAgo, 22), Day(twoMonthsAgo, 23), finance, owner, ct);
            Fund(invoice, Day(twoMonthsAgo, 26), finance);
            await PayAsync(run, finance, failFor: null, ct);
        }

        // ── Last month: a bonus, a reimbursement, a deduction; one run unfunded, one with a failed payment ──
        var lastMonthAdjustments = new Dictionary<string, (string Email, PayrollAdjustmentKind Kind, decimal Amount, string Description)[]>
        {
            ["DE"] = [("lukas.weber@acme.test", PayrollAdjustmentKind.Bonus, 1_500m, "Q3 performance bonus")],
            ["JP"] = [("aiko.tanaka@acme.test", PayrollAdjustmentKind.Reimbursement, 12_000m, "Home office equipment")],
            ["FR"] = [("camille.laurent@acme.test", PayrollAdjustmentKind.Allowance, 300m, "Mobility allowance")],
            ["NG"] = [("james.okoro@acme.test", PayrollAdjustmentKind.Deduction, 50_000m, "Salary advance recovery (1 of 2)")],
        };
        foreach (var country in Countries)
        {
            var adjustments = lastMonthAdjustments.GetValueOrDefault(country, []).Where(a => WorkerId(a.Email) is not null).Select(a => (WorkerId(a.Email)!.Value, a.Kind, a.Amount, a.Description)).ToArray();
            var run = await CreateRunAsync(organizationId, country, lastMonth, finance, adjustments, ct);
            await CalculateAsync(run, Day(lastMonth, 21), ct);
            var invoice = await ApproveAsync(run, Day(lastMonth, 22), Day(lastMonth, 23), finance, owner, ct);
            if (country == "NG")
            {
                continue; // approved, invoice issued, client has not paid: "awaiting funding" (and overdue after 14 days)
            }

            Fund(invoice, Day(lastMonth, 27), finance);
            await PayAsync(run, finance, failFor: country == "IN" ? WorkerId("priya.nair@acme.test") : null, ct);
        }

        // ── Contractor invoices after last month's payroll was billed: paid-but-unbilled, approved-unpaid, rejected, in review ──
        var earlier = now.AddHours(-30) < new DateTimeOffset(current.Start.ToDateTime(TimeOnly.MinValue), TimeSpan.Zero) ? now.AddHours(-2) : now.AddHours(-30);
        if (sofia is not null)
        {
            Paid(sofia, Number("SM", lastMonth), lastMonth, [new($"Brand design retainer — {lastMonth.Label}", 1m, sofia.Compensation.Amount), new("Stock photography licences (agreed with marketing)", 3m, 45m)],
                At(lastMonth.End.AddDays(-1), 9), finance, "Farid Haddad", At(lastMonth.End, 15), earlier, finance);
            var (inReview, lines) = ContractorInvoice.Submit(sofia, Number("SM", current), current.Start, current.End, [new($"Brand design retainer — {current.Label}", 1m, sofia.Compensation.Amount)], "Sending this one early because I am away in the last week of the month.", now.AddHours(-5));
            db.Set<ContractorInvoice>().Add(inReview);
            db.Set<ContractorInvoiceLine>().AddRange(lines);
        }

        if (mateo is not null)
        {
            var (rejected, rejectedLines) = ContractorInvoice.Submit(mateo, Number("MS", lastMonth), lastMonth.Start, lastMonth.End, [new("Mobile app — sprint 22 and 23", 190m, mateo.Compensation.Amount)], null, At(lastMonth.End.AddDays(-2), 17));
            rejected.Reject(managerUser, "Emily Clarke", $"190 hours is more than we agreed for {lastMonth.Label} — the cap is 160. Please split out the on-call hours and resubmit.", At(lastMonth.End.AddDays(-1), 9));
            db.Set<ContractorInvoice>().Add(rejected);
            db.Set<ContractorInvoiceLine>().AddRange(rejectedLines);

            // Same invoice number, corrected: allowed because the first one was rejected.
            var (approved, approvedLines) = ContractorInvoice.Submit(mateo, Number("MS", lastMonth), lastMonth.Start, lastMonth.End,
                [new("Mobile app — sprint 22 and 23", 152m, mateo.Compensation.Amount), new("On-call support (pre-approved)", 8m, mateo.Compensation.Amount)], "Corrected as discussed with Emily.", At(lastMonth.End.AddDays(-1), 13));
            approved.Approve(managerUser, "Emily Clarke", At(lastMonth.End, 10));
            db.Set<ContractorInvoice>().Add(approved);
            db.Set<ContractorInvoiceLine>().AddRange(approvedLines);
            await notifier.NotifyUserAsync(finance, "Contractor invoice ready to pay", $"{mateo.FullName}, invoice {approved.InvoiceNumber}: {approved.Total}.", $"/contractor-invoices/{approved.Id}", ct);

            var (toReview, toReviewLines) = ContractorInvoice.Submit(mateo, Number("MS", current) + "-A", current.Start, today, [new("Mobile app — sprint 24 (first half)", 41.5m, mateo.Compensation.Amount)], null, now.AddHours(-3));
            db.Set<ContractorInvoice>().Add(toReview);
            db.Set<ContractorInvoiceLine>().AddRange(toReviewLines);
            await notifier.NotifyUserAsync(managerUser, "Contractor invoice to review", $"{mateo.FullName} submitted invoice {toReview.InvoiceNumber} for {toReview.Total}.", $"/contractor-invoices/{toReview.Id}", ct);
        }

        await db.SaveChangesAsync(ct);

        // ── This month: one run in each open state ──
        Guid? lukas = WorkerId("lukas.weber@acme.test"), aiko = WorkerId("aiko.tanaka@acme.test");
        var germany = await CreateRunAsync(organizationId, "DE", current, finance, lukas is { } l ? [(l, PayrollAdjustmentKind.Bonus, 750m, "Spot bonus — payments migration")] : [], ct);
        await CalculateAsync(germany, today, ct, now.AddHours(-6));
        germany.Submit(finance, anyNegativeNetPay: false, now.AddHours(-4));
        await notifier.NotifyUserAsync(owner, "Payroll waiting for approval", $"Germany, {current.Label}: {germany.EmployeeCount} employees, {germany.TotalCost}. Submitted by Farid Haddad.", $"/payroll/runs/{germany.Id}", ct);

        var unitedKingdom = await CreateRunAsync(organizationId, "GB", current, finance, [], ct);
        await CalculateAsync(unitedKingdom, today, ct, now.AddHours(-2));

        await CreateRunAsync(organizationId, "JP", current, finance, aiko is { } a ? [(a, PayrollAdjustmentKind.Allowance, 30_000m, "Commuting allowance")] : [], ct);

        var france = await CreateRunAsync(organizationId, "FR", current, finance, [], ct);
        await CalculateAsync(france, today, ct, now.AddHours(-28));
        france.Submit(finance, anyNegativeNetPay: false, now.AddHours(-26));
        france.Reject("Camille's Q3 commission is missing. Add it as a bonus and resubmit.", now.AddHours(-20));
        await notifier.NotifyUserAsync(finance, "Payroll run sent back", $"France, {current.Label} was rejected by Olivia Bennett: Camille's Q3 commission is missing.", $"/payroll/runs/{france.Id}", ct);

        await db.SaveChangesAsync(ct);
    }

    private async Task<Worker?> LoadWorkerAsync(Guid? workerId, CancellationToken ct) =>
        workerId is { } id ? await db.Set<Worker>().FirstOrDefaultAsync(w => w.Id == id, ct) : null;

    private async Task<PayrollRun> CreateRunAsync(Guid organizationId, string country, PayPeriod period, Guid createdBy, (Guid WorkerId, PayrollAdjustmentKind Kind, decimal Amount, string Description)[] adjustments, CancellationToken ct)
    {
        var run = PayrollRun.Create(organizationId, CountryCatalog.Get(country), period);
        db.Set<PayrollRun>().Add(run);
        foreach (var adjustment in adjustments)
        {
            db.Set<PayrollAdjustment>().Add(PayrollAdjustment.Create(run, adjustment.WorkerId, adjustment.Kind, new Money(adjustment.Amount, run.Currency), adjustment.Description, createdBy));
        }

        await db.SaveChangesAsync(ct); // the calculation reads adjustments from the database
        return run;
    }

    private async Task CalculateAsync(PayrollRun run, DateOnly on, CancellationToken ct, DateTimeOffset? at = null)
    {
        await calculation.CalculateAsync(run, on, at ?? At(on, 9), ct);
        await db.SaveChangesAsync(ct);
    }

    private async Task<ClientInvoice> ApproveAsync(PayrollRun run, DateOnly submittedOn, DateOnly approvedOn, Guid submitter, Guid approver, CancellationToken ct)
    {
        var approvedAt = At(approvedOn, 15);
        run.Submit(submitter, anyNegativeNetPay: false, At(submittedOn, 11));
        run.Approve(approver, approverIsOwner: true, approvedAt);
        var payslips = await db.Set<Payslip>().Where(p => p.PayrollRunId == run.Id).ToListAsync(ct);
        payslips.ForEach(p => p.FinalizeSnapshot(approvedAt));
        var invoice = await billing.IssueForRunAsync(run, approvedOn, approvedAt, ct);
        db.Set<AuditEntry>().Add(AuditEntry.Create(run.OrganizationId, approver, "Olivia Bennett", "payroll_run.approved", nameof(PayrollRun), run.Id,
            $"Approved {CountryCatalog.Get(run.CountryCode).Name} {run.Period.Label}: {run.EmployeeCount} payslips, {run.TotalCost}; invoiced as {invoice.Number}", null, approvedAt));
        await db.SaveChangesAsync(ct);
        return invoice;
    }

    private void Fund(ClientInvoice invoice, DateOnly on, Guid recordedBy) =>
        db.Set<ClientInvoicePayment>().Add(invoice.RecordPayment(invoice.Outstanding, on, $"ACME-WIRE-{invoice.Number}", recordedBy, At(on, 10)));

    private async Task PayAsync(PayrollRun run, Guid requestedBy, Guid? failFor, CancellationToken ct)
    {
        var paidAt = At(run.PayDate, 8);
        var payslips = await db.Set<Payslip>().Where(p => p.PayrollRunId == run.Id).ToListAsync(ct);
        run.RequestPayout(paidAt.AddMinutes(-5));
        foreach (var payslip in payslips.Where(p => p.Net.Amount > 0m))
        {
            var payment = Payment.ForPayslip(payslip, requestedBy, paidAt.AddMinutes(-5));
            if (payslip.WorkerId == failFor)
            {
                payment.RecordFailure("beneficiary_account_rejected", "The beneficiary bank rejected the transfer. Check the bank details and retry.", paidAt);
            }
            else
            {
                payment.RecordSuccess($"SIM-{payment.Id.ToString("N")[..16].ToUpperInvariant()}", paidAt);
            }

            db.Set<Payment>().Add(payment);
        }

        if (failFor is null || payslips.All(p => p.WorkerId != failFor))
        {
            run.MarkPaid(paidAt);
        }

        await db.SaveChangesAsync(ct);
    }

    private void Paid(Worker contractor, string number, PayPeriod period, ContractorInvoiceLineDraft[] lines, DateTimeOffset submittedAt, Guid reviewer, string reviewerName, DateTimeOffset approvedAt, DateTimeOffset paidAt, Guid paidBy)
    {
        var (invoice, built) = ContractorInvoice.Submit(contractor, number, period.Start, period.End, lines, null, submittedAt);
        invoice.Approve(reviewer, reviewerName, approvedAt);
        var payment = Payment.ForContractorInvoice(invoice, contractor.CountryCode, paidBy, paidAt.AddMinutes(-3));
        payment.RecordSuccess($"SIM-{payment.Id.ToString("N")[..16].ToUpperInvariant()}", paidAt);
        invoice.MarkPaid(paidAt);
        db.Set<ContractorInvoice>().Add(invoice);
        db.Set<ContractorInvoiceLine>().AddRange(built);
        db.Set<Payment>().Add(payment);
    }

    private static string Number(string prefix, PayPeriod period) => $"{prefix}-{period}";

    private static DateOnly Day(PayPeriod period, int day) => new(period.Year, period.Month, day);

    private static DateTimeOffset At(DateOnly date, int hour) => new(date.ToDateTime(new TimeOnly(hour, 0)), TimeSpan.Zero);
}
