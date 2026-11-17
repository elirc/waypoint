using Microsoft.EntityFrameworkCore;
using Waypoint.Application.Abstractions;
using Waypoint.Application.Common;
using Waypoint.Domain.Common;
using Waypoint.Domain.Countries;
using Waypoint.Domain.Identity;
using Waypoint.Domain.Pay;
using Waypoint.Domain.Workforce;

namespace Waypoint.Application.Pay;

// HOW MONEY LEAVES (docs/journal/25-money-movement-failure-modes.md):
//   1. A use case records the INTENT: a Payment row in status Pending, with a unique idempotency key, plus an outbox
//      event — in one database transaction. No provider call happens on the request thread.
//   2. The PaymentProcessor (an outbox subscriber) hands each pending payment to IPaymentGateway and records the answer.
//   3. If anything fails between 1 and 2, or during 2, the outbox redelivers and the provider sees the SAME key again.

public sealed record PayoutRequested(int NewPayments, int Retried, bool AlreadyComplete);

/// <summary>Releases net pay for an approved run. Requires the client's funding invoice to be paid first.</summary>
public sealed class PayPayrollRun(IAppDb db, ICurrentUser currentUser, IAuditLog audit, TimeProvider clock) : IUseCase
{
    public Task<PayoutRequested> Handle(Guid runId, CancellationToken ct)
    {
        currentUser.Require(Permissions.PayrollApprove);

        // Concurrent payouts of one run used to deadlock: each request inserted its payment rows in primary-key
        // order, and the keys are fresh per request, so two transactions took the idempotency index's locks in
        // opposite orders. Locking the run first makes the second request wait and then see the first one's payments.
        return db.InTransactionAsync(async () =>
        {
            await db.LockForUpdateAsync<PayrollRun>(runId, ct);
            return await PayLockedAsync(runId, ct);
        }, ct);
    }

    private async Task<PayoutRequested> PayLockedAsync(Guid runId, CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        var run = await PayrollMapping.LoadRunAsync(db, runId, ct);
        if (run.Status == PayrollRunStatus.Paid)
        {
            throw new ConflictException("This run has already been paid.");
        }

        if (run.Status != PayrollRunStatus.Approved)
        {
            throw new ConflictException("Only an approved run can be paid.");
        }

        // Funding before payout: an EOR does not lend the client its payroll.
        if (run.ClientInvoiceId is { } invoiceId)
        {
            var invoice = await db.Set<ClientInvoice>().AsNoTracking().FirstAsync(i => i.Id == invoiceId, ct);
            if (invoice.Status != ClientInvoiceStatus.Paid)
            {
                throw new ConflictException(invoice.Status == ClientInvoiceStatus.Void
                    ? $"The funding invoice {invoice.Number} was voided, so this run cannot be paid out. Contact Waypoint support."
                    : $"This payroll is not funded yet: invoice {invoice.Number} has {invoice.Outstanding} outstanding. Record the client's payment under Billing first.");
            }
        }

        var payslips = await db.Set<Payslip>().AsNoTracking().Where(p => p.PayrollRunId == run.Id && p.IsFinal).OrderBy(p => p.WorkerName).ThenBy(p => p.Id).ToListAsync(ct);
        var existing = await db.Set<Payment>().Where(p => p.PayrollRunId == run.Id).ToDictionaryAsync(p => p.TargetId, ct);
        int created = 0, retried = 0;
        foreach (var payslip in payslips.Where(p => p.Net.Amount > 0m))
        {
            if (!existing.TryGetValue(payslip.Id, out var payment))
            {
                db.Set<Payment>().Add(Payment.ForPayslip(payslip, currentUser.UserId, now));
                created++;
            }
            else if (payment.Status == PaymentStatus.Failed)
            {
                payment.Retry(currentUser.UserId, now, raiseRequest: false);
                retried++;
            }
        }

        var outstanding = created + retried + existing.Values.Count(p => p.Status == PaymentStatus.Pending);
        if (outstanding == 0)
        {
            run.MarkPaid(now); // nothing (left) to send, e.g. every net pay was zero
        }
        else
        {
            run.RequestPayout(now);
        }

        audit.Record("payroll_run.payout_requested", nameof(PayrollRun), run.Id,
            $"Requested payout of {CountryCatalog.Get(run.CountryCode).Name} {run.Period.Label}: {created} new, {retried} retried", new { created, retried });
        // payments (organization, idempotency_key) is unique: a double click cannot create two payments for one payslip.
        await db.SaveOrConflictAsync("A payout for this run is already in progress.", ct);
        return new PayoutRequested(created, retried, outstanding == 0);
    }
}

public sealed class PayContractorInvoice(IAppDb db, ICurrentUser currentUser, IAuditLog audit, TimeProvider clock) : IUseCase
{
    public async Task<Guid> Handle(Guid invoiceId, CancellationToken ct)
    {
        currentUser.Require(Permissions.ContractorInvoicesPay);
        var now = clock.GetUtcNow();
        var invoice = await db.Set<ContractorInvoice>().FirstOrDefaultAsync(i => i.Id == invoiceId, ct) ?? throw new NotFoundException("Contractor invoice");
        invoice.EnsurePayable();

        // One Payment row per invoice, for ever. Paying "again" means retrying that row, never adding another.
        var key = Payment.KeyFor(PaymentPurpose.ContractorInvoice, invoice.Id);
        var payment = await db.Set<Payment>().FirstOrDefaultAsync(p => p.IdempotencyKey == key, ct);
        if (payment is null)
        {
            var country = await db.Set<Worker>().Where(w => w.Id == invoice.WorkerId).Select(w => w.CountryCode).FirstAsync(ct);
            payment = Payment.ForContractorInvoice(invoice, country, currentUser.UserId, now);
            db.Set<Payment>().Add(payment);
        }
        else if (payment.Status == PaymentStatus.Pending)
        {
            throw new ConflictException("A payment for this invoice is already being processed.");
        }
        else
        {
            payment.Retry(currentUser.UserId, now, raiseRequest: true); // throws if it already succeeded
        }

        audit.Record("contractor_invoice.payment_requested", nameof(ContractorInvoice), invoice.Id, $"Requested payment of {invoice.Total} to {invoice.ContractorName} for invoice {invoice.InvoiceNumber}", new { payment.Id, payment.IdempotencyKey });
        await db.SaveOrConflictAsync("A payment for this invoice is already being processed.", ct);
        return payment.Id;
    }
}

/// <summary>Retries one failed payment (same row, same idempotency key).</summary>
public sealed class RetryPayment(IAppDb db, ICurrentUser currentUser, IAuditLog audit, TimeProvider clock) : IUseCase
{
    public async Task Handle(Guid paymentId, CancellationToken ct)
    {
        currentUser.RequireAny(Permissions.PayrollApprove, Permissions.ContractorInvoicesPay);
        var now = clock.GetUtcNow();
        var payment = await db.Set<Payment>().FirstOrDefaultAsync(p => p.Id == paymentId, ct) ?? throw new NotFoundException("Payment");
        currentUser.Require(payment.Purpose == PaymentPurpose.Payslip ? Permissions.PayrollApprove : Permissions.ContractorInvoicesPay);

        if (payment.Purpose == PaymentPurpose.Payslip)
        {
            var run = await PayrollMapping.LoadRunAsync(db, payment.PayrollRunId!.Value, ct);
            payment.Retry(currentUser.UserId, now, raiseRequest: false);
            run.RequestPayout(now);
        }
        else
        {
            payment.Retry(currentUser.UserId, now, raiseRequest: true);
        }

        audit.Record("payment.retried", nameof(Payment), payment.Id, $"Retried payment of {payment.Amount} to {payment.BeneficiaryName} (attempt {payment.Attempts + 1})");
        await db.SaveChangesAsync(ct);
    }
}

public sealed record PaymentDto(Guid Id, PaymentPurpose Purpose, Guid TargetId, string BeneficiaryName, string Description, Money Amount, PaymentStatus Status, string? ProviderReference, string? FailureCode, string? FailureMessage, int Attempts, DateTimeOffset RequestedAt, DateTimeOffset? CompletedAt);

internal static class PaymentMapping
{
    public static PaymentDto ToDto(Payment p) =>
        new(p.Id, p.Purpose, p.TargetId, p.BeneficiaryName, p.Description, p.Amount, p.Status, p.ProviderReference, p.FailureCode, p.FailureMessage, p.Attempts, p.RequestedAt, p.CompletedAt);
}

/// <summary>
/// Sends pending payments. Runs inside the outbox dispatcher's transaction, so the recorded outcome and the
/// "message processed" flag commit together. It is safe to run twice for the same message:
/// - a payment that already has an outcome is skipped (only Pending rows are sent);
/// - a payment whose outcome was lost (crash after the provider call, before commit) is sent again with the same
///   idempotency key, and the provider answers with the original result instead of moving money again.
/// A provider exception means "outcome unknown": it propagates, nothing is recorded, and the outbox retries with backoff.
/// </summary>
public sealed class PaymentProcessor(IAppDb db, IPaymentGateway gateway, IAuditLog audit, INotifier notifier, TimeProvider clock) : IOutboxSubscriber
{
    private sealed record PaymentRequestedPayload(Guid PaymentId);

    private sealed record PayoutRequestedPayload(Guid PayrollRunId);

    public bool Handles(string eventType) => eventType is "payment.requested" or "payroll_run.payout_requested";

    public async Task HandleAsync(OutboxEnvelope envelope, CancellationToken ct)
    {
        if (envelope.EventType == "payment.requested")
        {
            var paymentId = envelope.Payload<PaymentRequestedPayload>().PaymentId;
            var payment = await db.Set<Payment>().FirstOrDefaultAsync(p => p.Id == paymentId && p.Status == PaymentStatus.Pending, ct);
            if (payment is not null)
            {
                await SendAsync(payment, ct);
            }

            return;
        }

        var runId = envelope.Payload<PayoutRequestedPayload>().PayrollRunId;
        var run = await db.Set<PayrollRun>().FirstOrDefaultAsync(r => r.Id == runId, ct);
        if (run is null || run.Status != PayrollRunStatus.Approved)
        {
            return; // already paid (redelivery) or gone
        }

        var pending = await db.Set<Payment>().Where(p => p.PayrollRunId == run.Id && p.Status == PaymentStatus.Pending).OrderBy(p => p.BeneficiaryName).ThenBy(p => p.Id).ToListAsync(ct);
        var failed = 0;
        foreach (var payment in pending)
        {
            if (!await SendAsync(payment, ct))
            {
                failed++;
            }
        }

        var country = CountryCatalog.Get(run.CountryCode).Name;
        var stillFailed = failed + await db.Set<Payment>().CountAsync(p => p.PayrollRunId == run.Id && p.Status == PaymentStatus.Failed, ct);
        if (stillFailed == 0)
        {
            run.MarkPaid(clock.GetUtcNow());
            audit.Record("payroll_run.paid", nameof(PayrollRun), run.Id, $"All net pay for {country} {run.Period.Label} was paid");
            await notifier.NotifyPermissionAsync(Permissions.PayrollManage, "Payroll paid", $"{country}, {run.Period.Label}: every payment succeeded.", $"/payroll/runs/{run.Id}", ct);
        }
        else if (failed > 0)
        {
            await notifier.NotifyPermissionAsync(Permissions.PayrollApprove, "Payroll payments failed", $"{country}, {run.Period.Label}: {failed} payment(s) were declined. Review and retry them.", $"/payroll/runs/{run.Id}", ct);
        }
    }

    /// <summary>Returns true if the payment succeeded.</summary>
    private async Task<bool> SendAsync(Payment payment, CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        var result = await gateway.SendAsync(new PaymentInstruction(payment.IdempotencyKey, payment.Amount, payment.BeneficiaryName, payment.BeneficiaryCountry, payment.Description), ct);
        if (!result.Succeeded)
        {
            payment.RecordFailure(result.FailureCode ?? "declined", result.FailureMessage ?? "The payment provider declined the payment.", now);
            audit.Record("payment.failed", nameof(Payment), payment.Id, $"Payment of {payment.Amount} to {payment.BeneficiaryName} failed: {payment.FailureCode}");
            if (payment.Purpose == PaymentPurpose.ContractorInvoice)
            {
                await notifier.NotifyPermissionAsync(Permissions.ContractorInvoicesPay, "Contractor payment failed", $"{payment.Amount} to {payment.BeneficiaryName} was declined ({payment.FailureMessage}). Retry it from the invoice.", $"/contractor-invoices/{payment.TargetId}", ct);
            }

            return false;
        }

        payment.RecordSuccess(result.ProviderReference ?? "", now);
        audit.Record("payment.succeeded", nameof(Payment), payment.Id, $"Paid {payment.Amount} to {payment.BeneficiaryName} ({payment.ProviderReference})");
        if (payment.Purpose == PaymentPurpose.ContractorInvoice)
        {
            var invoice = await db.Set<ContractorInvoice>().FirstAsync(i => i.Id == payment.TargetId, ct);
            invoice.MarkPaid(now);
            await notifier.NotifyWorkerAsync(invoice.WorkerId, "Invoice paid", $"Your invoice {invoice.InvoiceNumber} for {invoice.Total} has been paid.", "/me/pay", ct);
        }
        else
        {
            await notifier.NotifyWorkerAsync(payment.WorkerId, "You have been paid", $"{payment.Description}: {payment.Amount} is on its way to your bank account.", $"/me/pay/payslips/{payment.TargetId}", ct);
        }

        return true;
    }
}
