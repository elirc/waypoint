using Waypoint.Domain.Common;

namespace Waypoint.Domain.Pay;

public enum PaymentStatus
{
    /// <summary>Recorded and handed (or about to be handed) to the payment provider. The outcome is not known yet.</summary>
    Pending,
    Succeeded,
    /// <summary>The provider declined it. Nothing moved; it can be retried.</summary>
    Failed,
}

public enum PaymentPurpose
{
    /// <summary>Net pay of one payslip.</summary>
    Payslip,
    ContractorInvoice,
}

/// <summary>Asks the payment processor (an outbox subscriber) to send this payment.</summary>
public sealed record PaymentRequested(Guid PaymentId) : IDomainEvent
{
    public string EventType => "payment.requested";
}

public sealed record PaymentSucceeded(Guid PaymentId, PaymentPurpose Purpose, Guid TargetId, Guid WorkerId, decimal Amount, string Currency) : IDomainEvent
{
    public string EventType => "payment.succeeded";
}

public sealed record PaymentFailed(Guid PaymentId, PaymentPurpose Purpose, Guid TargetId, Guid WorkerId, string FailureCode) : IDomainEvent
{
    public string EventType => "payment.failed";
}

/// <summary>
/// One outgoing payment to a worker. There is exactly ONE row per thing that can be paid (a payslip, a contractor
/// invoice): <see cref="IdempotencyKey"/> is derived from the target and is unique in the database. A retry reuses
/// the row and the key, so the provider can recognise it and nobody is paid twice.
/// </summary>
public sealed class Payment : TenantEntity
{
    private Payment()
    {
    }

    public PaymentPurpose Purpose { get; private set; }

    /// <summary>The payslip or contractor invoice being paid.</summary>
    public Guid TargetId { get; private set; }

    public Guid WorkerId { get; private set; }

    /// <summary>Set for payslip payments, so a run's payments can be found together.</summary>
    public Guid? PayrollRunId { get; private set; }

    public string BeneficiaryName { get; private set; } = "";

    public string BeneficiaryCountry { get; private set; } = "";

    public string Description { get; private set; } = "";

    public Money Amount { get; private set; }

    public PaymentStatus Status { get; private set; }

    public string IdempotencyKey { get; private set; } = "";

    public string? ProviderReference { get; private set; }

    public string? FailureCode { get; private set; }

    public string? FailureMessage { get; private set; }

    /// <summary>How many times the payment has been handed to the provider.</summary>
    public int Attempts { get; private set; }

    public Guid? RequestedByUserId { get; private set; }

    public DateTimeOffset RequestedAt { get; private set; }

    public DateTimeOffset? CompletedAt { get; private set; }

    public static string KeyFor(PaymentPurpose purpose, Guid targetId) => purpose switch
    {
        PaymentPurpose.Payslip => $"payslip:{targetId:N}",
        PaymentPurpose.ContractorInvoice => $"contractor_invoice:{targetId:N}",
        _ => throw new DomainException("unknown_purpose", "Unknown payment purpose."),
    };

    public static Payment ForPayslip(Payslip payslip, Guid? requestedByUserId, DateTimeOffset now)
    {
        Guard.Against(!payslip.IsFinal, "payslip_not_final", "Only final payslips can be paid.");
        return Create(payslip.OrganizationId, PaymentPurpose.Payslip, payslip.Id, payslip.WorkerId, payslip.PayrollRunId, payslip.WorkerName, payslip.CountryCode,
            $"Salary {new PayPeriod(payslip.Year, payslip.Month).Label}", payslip.Net, requestedByUserId, now);
    }

    public static Payment ForContractorInvoice(ContractorInvoice invoice, string beneficiaryCountry, Guid? requestedByUserId, DateTimeOffset now)
    {
        invoice.EnsurePayable();
        var payment = Create(invoice.OrganizationId, PaymentPurpose.ContractorInvoice, invoice.Id, invoice.WorkerId, null, invoice.ContractorName, beneficiaryCountry,
            $"Invoice {invoice.InvoiceNumber}", invoice.Total, requestedByUserId, now);
        payment.Raise(new PaymentRequested(payment.Id));
        return payment;
    }

    public void RecordSuccess(string providerReference, DateTimeOffset now)
    {
        if (Status == PaymentStatus.Succeeded)
        {
            return; // The same success delivered twice changes nothing.
        }

        Guard.Against(Status != PaymentStatus.Pending, "invalid_transition", "Only a pending payment can complete.");
        var reference = Guard.NotBlank(providerReference, "Provider reference", 100); // validate first, then mutate
        Status = PaymentStatus.Succeeded;
        ProviderReference = reference;
        FailureCode = null;
        FailureMessage = null;
        Attempts++;
        CompletedAt = now;
        Raise(new PaymentSucceeded(Id, Purpose, TargetId, WorkerId, Amount.Amount, Amount.Currency));
    }

    public void RecordFailure(string failureCode, string failureMessage, DateTimeOffset now)
    {
        Guard.Against(Status != PaymentStatus.Pending, "invalid_transition", "Only a pending payment can fail.");
        var code = Guard.NotBlank(failureCode, "Failure code", 60); // validate first, then mutate
        Status = PaymentStatus.Failed;
        FailureCode = code;
        FailureMessage = failureMessage.Length > 300 ? failureMessage[..300] : failureMessage;
        Attempts++;
        CompletedAt = now;
        Raise(new PaymentFailed(Id, Purpose, TargetId, WorkerId, FailureCode));
    }

    /// <summary>
    /// Puts a failed payment back in the queue with the SAME idempotency key. A succeeded payment can never be retried.
    /// <paramref name="raiseRequest"/> is false for payslip payments: those are sent by the run's payout request.
    /// </summary>
    public void Retry(Guid? requestedByUserId, DateTimeOffset now, bool raiseRequest)
    {
        Guard.Against(Status == PaymentStatus.Succeeded, "already_paid", "This payment already succeeded.");
        Guard.Against(Status == PaymentStatus.Pending, "payment_in_progress", "This payment is still being processed.");
        Status = PaymentStatus.Pending;
        RequestedByUserId = requestedByUserId;
        RequestedAt = now;
        CompletedAt = null;
        if (raiseRequest)
        {
            Raise(new PaymentRequested(Id));
        }
    }

    private static Payment Create(Guid organizationId, PaymentPurpose purpose, Guid targetId, Guid workerId, Guid? payrollRunId, string beneficiaryName, string beneficiaryCountry, string description, Money amount, Guid? requestedByUserId, DateTimeOffset now)
    {
        Guard.Against(amount.Amount <= 0m, "invalid_amount", "There is nothing to pay.");
        return new Payment
        {
            OrganizationId = organizationId,
            Purpose = purpose,
            TargetId = targetId,
            WorkerId = workerId,
            PayrollRunId = payrollRunId,
            BeneficiaryName = beneficiaryName,
            BeneficiaryCountry = beneficiaryCountry,
            Description = description,
            Amount = amount.Rounded(),
            Status = PaymentStatus.Pending,
            IdempotencyKey = KeyFor(purpose, targetId),
            RequestedByUserId = requestedByUserId,
            RequestedAt = now,
        };
    }
}

/// <summary>
/// "I have already handled outbox message X." The outbox delivers at least once; a handler whose effect is not
/// naturally idempotent (sending a notification, for example) inserts one of these first and skips if it exists.
/// </summary>
public sealed class PayEventReceipt : TenantEntity
{
    private PayEventReceipt()
    {
    }

    public Guid MessageId { get; private set; }

    public string Handler { get; private set; } = "";

    public DateTimeOffset HandledAt { get; private set; }

    public static PayEventReceipt Create(Guid organizationId, Guid messageId, string handler, DateTimeOffset now) => new()
    {
        OrganizationId = organizationId,
        MessageId = messageId,
        Handler = handler,
        HandledAt = now,
    };
}
