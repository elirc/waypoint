using Waypoint.Domain.Common;
using Waypoint.Domain.Workforce;

namespace Waypoint.Domain.Pay;

public enum ContractorInvoiceStatus
{
    /// <summary>Sent by the contractor; waiting for their manager or finance.</summary>
    Submitted,
    /// <summary>Accepted; waiting for finance to pay it.</summary>
    Approved,
    Rejected,
    /// <summary>The payment to the contractor succeeded.</summary>
    Paid,
}

public sealed record ContractorInvoiceSubmitted(Guid ContractorInvoiceId, Guid WorkerId, decimal Total, string Currency) : IDomainEvent
{
    public string EventType => "contractor_invoice.submitted";
}

public sealed record ContractorInvoiceApproved(Guid ContractorInvoiceId, Guid WorkerId, Guid ApprovedByUserId) : IDomainEvent
{
    public string EventType => "contractor_invoice.approved";
}

public sealed record ContractorInvoiceRejected(Guid ContractorInvoiceId, Guid WorkerId, string Reason) : IDomainEvent
{
    public string EventType => "contractor_invoice.rejected";
}

public sealed record ContractorInvoicePaid(Guid ContractorInvoiceId, Guid WorkerId, decimal Total, string Currency) : IDomainEvent
{
    public string EventType => "contractor_invoice.paid";
}

/// <summary>One line a contractor wants to bill. For hourly contractors <see cref="Quantity"/> is hours and <see cref="UnitPrice"/> the contract rate.</summary>
public sealed record ContractorInvoiceLineDraft(string Description, decimal Quantity, decimal UnitPrice);

/// <summary>
/// An invoice from a contractor to the client. Submitted → approved/rejected → paid.
/// The contractor's own invoice number is unique per contractor (enforced by a database index), which is the duplicate guard.
/// </summary>
public sealed class ContractorInvoice : TenantEntity
{
    public const int MaxLines = 20;

    private ContractorInvoice()
    {
    }

    public Guid WorkerId { get; private set; }

    /// <summary>Snapshot, so the list reads correctly even if the contractor is renamed later.</summary>
    public string ContractorName { get; private set; } = "";

    /// <summary>The contractor's own reference, e.g. "2026-011".</summary>
    public string InvoiceNumber { get; private set; } = "";

    public ContractorInvoiceStatus Status { get; private set; }

    public DateOnly PeriodStart { get; private set; }

    public DateOnly PeriodEnd { get; private set; }

    public Money Total { get; private set; }

    public string? Notes { get; private set; }

    public Guid? AttachmentFileId { get; private set; }

    public DateTimeOffset SubmittedAt { get; private set; }

    public Guid? ReviewedByUserId { get; private set; }

    public string? ReviewedByName { get; private set; }

    public DateTimeOffset? ReviewedAt { get; private set; }

    public string? RejectionReason { get; private set; }

    public DateTimeOffset? PaidAt { get; private set; }

    /// <summary>Set when the amount was passed through to the client on a Waypoint invoice, so it is billed exactly once.</summary>
    public Guid? BilledOnInvoiceId { get; private set; }

    public static (ContractorInvoice Invoice, IReadOnlyList<ContractorInvoiceLine> Lines) Submit(
        Worker contractor,
        string invoiceNumber,
        DateOnly periodStart,
        DateOnly periodEnd,
        IReadOnlyList<ContractorInvoiceLineDraft> lines,
        string? notes,
        DateTimeOffset now)
    {
        Guard.Against(contractor.Type != WorkerType.Contractor, "not_a_contractor", "Only contractors submit invoices; employees are paid through payroll.");
        Guard.Against(contractor.Status is not (WorkerStatus.Active or WorkerStatus.Offboarding or WorkerStatus.Ended), "contractor_not_active", "Invoices can be submitted once the engagement is active.");
        Guard.Against(periodEnd < periodStart, "invalid_period", "The period end cannot be before its start.");
        Guard.Against(lines.Count == 0, "no_lines", "Add at least one line.");
        Guard.Against(lines.Count > MaxLines, "too_many_lines", $"An invoice can have at most {MaxLines} lines.");

        var currency = contractor.Compensation.Currency;
        var invoice = new ContractorInvoice
        {
            OrganizationId = contractor.OrganizationId,
            WorkerId = contractor.Id,
            ContractorName = contractor.FullName,
            InvoiceNumber = Guard.NotBlank(invoiceNumber, "Invoice number", 40),
            Status = ContractorInvoiceStatus.Submitted,
            PeriodStart = periodStart,
            PeriodEnd = periodEnd,
            Notes = string.IsNullOrWhiteSpace(notes) ? null : Guard.NotBlank(notes, "Notes", 1000),
            SubmittedAt = now,
        };

        var built = lines.Select((line, index) => ContractorInvoiceLine.Create(invoice, index + 1, line, currency)).ToList();
        invoice.Total = Money.Sum(built.Select(l => l.Amount), currency);
        Guard.Against(invoice.Total.Amount <= 0m, "invalid_total", "The invoice total must be greater than zero.");
        invoice.Raise(new ContractorInvoiceSubmitted(invoice.Id, invoice.WorkerId, invoice.Total.Amount, currency));
        return (invoice, built);
    }

    public void AttachFile(Guid fileId)
    {
        Guard.Against(Status != ContractorInvoiceStatus.Submitted, "invalid_transition", "Attachments can only be added while the invoice is in review.");
        AttachmentFileId = fileId;
    }

    public void Approve(Guid reviewerUserId, string reviewerName, DateTimeOffset now)
    {
        Guard.Against(Status != ContractorInvoiceStatus.Submitted, "invalid_transition", $"An invoice that is {Status.ToString().ToLowerInvariant()} cannot be approved.");
        Status = ContractorInvoiceStatus.Approved;
        ReviewedByUserId = reviewerUserId;
        ReviewedByName = reviewerName;
        ReviewedAt = now;
        Raise(new ContractorInvoiceApproved(Id, WorkerId, reviewerUserId));
    }

    public void Reject(Guid reviewerUserId, string reviewerName, string reason, DateTimeOffset now)
    {
        Guard.Against(Status != ContractorInvoiceStatus.Submitted, "invalid_transition", $"An invoice that is {Status.ToString().ToLowerInvariant()} cannot be rejected.");
        var rejection = Guard.NotBlank(reason, "Reason", 500); // validate first, then mutate
        Status = ContractorInvoiceStatus.Rejected;
        RejectionReason = rejection;
        ReviewedByUserId = reviewerUserId;
        ReviewedByName = reviewerName;
        ReviewedAt = now;
        Raise(new ContractorInvoiceRejected(Id, WorkerId, RejectionReason));
    }

    /// <summary>Guard used before a payment is created for this invoice.</summary>
    public void EnsurePayable() =>
        Guard.Against(Status != ContractorInvoiceStatus.Approved, "invalid_transition",
            Status == ContractorInvoiceStatus.Paid ? "This invoice has already been paid." : "Only an approved invoice can be paid.");

    /// <summary>Idempotent: the payment processor may deliver the same success twice.</summary>
    public void MarkPaid(DateTimeOffset now)
    {
        if (Status == ContractorInvoiceStatus.Paid)
        {
            return;
        }

        Guard.Against(Status != ContractorInvoiceStatus.Approved, "invalid_transition", "Only an approved invoice can be paid.");
        Status = ContractorInvoiceStatus.Paid;
        PaidAt = now;
        Raise(new ContractorInvoicePaid(Id, WorkerId, Total.Amount, Total.Currency));
    }

    public void MarkBilled(Guid clientInvoiceId)
    {
        Guard.Against(Status != ContractorInvoiceStatus.Paid, "invalid_transition", "Only a paid contractor invoice is passed through to the client.");
        Guard.Against(BilledOnInvoiceId is not null, "already_billed", "This contractor invoice was already billed to the client.");
        BilledOnInvoiceId = clientInvoiceId;
    }

    /// <summary>The draft client invoice that carried this pass-through was deleted, or the issued one was voided.</summary>
    public void ReleaseBilling() => BilledOnInvoiceId = null;
}

public sealed class ContractorInvoiceLine : TenantEntity
{
    private ContractorInvoiceLine()
    {
    }

    public Guid ContractorInvoiceId { get; private set; }

    public int Sequence { get; private set; }

    public string Description { get; private set; } = "";

    public decimal Quantity { get; private set; }

    public Money UnitPrice { get; private set; }

    public Money Amount { get; private set; }

    internal static ContractorInvoiceLine Create(ContractorInvoice invoice, int sequence, ContractorInvoiceLineDraft draft, string currency)
    {
        Guard.Against(draft.Quantity <= 0m, "invalid_quantity", "Quantity must be greater than zero.");
        Guard.Against(draft.Quantity > 10_000m, "invalid_quantity", "Quantity is implausibly large.");
        Guard.Against(decimal.Round(draft.Quantity, 2) != draft.Quantity, "invalid_quantity", "Quantity can have at most two decimal places.");
        Guard.Against(draft.UnitPrice <= 0m, "invalid_unit_price", "Unit price must be greater than zero.");
        var unitPrice = new Money(draft.UnitPrice, currency);
        Guard.Against(unitPrice.Rounded() != unitPrice, "invalid_unit_price", $"{currency} amounts cannot have that many decimal places.");
        return new ContractorInvoiceLine
        {
            OrganizationId = invoice.OrganizationId,
            ContractorInvoiceId = invoice.Id,
            Sequence = sequence,
            Description = Guard.NotBlank(draft.Description, "Description", 200),
            Quantity = draft.Quantity,
            UnitPrice = unitPrice,
            Amount = (unitPrice * draft.Quantity).Rounded(),
        };
    }
}
