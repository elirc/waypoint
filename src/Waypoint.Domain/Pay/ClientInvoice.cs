using System.Globalization;
using Waypoint.Domain.Common;

namespace Waypoint.Domain.Pay;

public enum ClientInvoiceKind
{
    Invoice,
    /// <summary>Reduces what the client owes on an issued invoice. Issued documents are corrected with these, never edited.</summary>
    CreditNote,
}

public enum ClientInvoiceStatus
{
    /// <summary>Being assembled. Has no number yet and may be deleted.</summary>
    Draft,
    /// <summary>Numbered and sent. Immutable from here on. "Overdue" is this status plus a due date in the past.</summary>
    Issued,
    Paid,
    /// <summary>Cancelled by a full credit note.</summary>
    Void,
}

public enum ClientInvoiceLineKind
{
    /// <summary>Gross pay + reimbursements + employer contributions of one payroll run, converted to the billing currency.</summary>
    PayrollFunding,
    /// <summary>Waypoint's fee per employee on the run.</summary>
    ManagementFee,
    /// <summary>A contractor invoice Waypoint paid on the client's behalf.</summary>
    ContractorPassThrough,
    /// <summary>Waypoint's fee per contractor paid in the month.</summary>
    ContractorFee,
    /// <summary>A credit-note line.</summary>
    Credit,
}

public sealed record ClientInvoiceIssued(Guid ClientInvoiceId, string Number, ClientInvoiceKind Kind, decimal Total, string Currency, DateOnly DueDate) : IDomainEvent
{
    public string EventType => "client_invoice.issued";
}

public sealed record ClientInvoicePaid(Guid ClientInvoiceId, string Number, decimal Total, string Currency) : IDomainEvent
{
    public string EventType => "client_invoice.paid";
}

public sealed record ClientInvoiceVoided(Guid ClientInvoiceId, string Number) : IDomainEvent
{
    public string EventType => "client_invoice.voided";
}

/// <summary>Waypoint's price list. Illustrative; a real platform prices per client contract.</summary>
public static class PlatformFees
{
    /// <summary>Charged per employee on every approved payroll run.</summary>
    public static readonly Money EorManagementFee = new(599m, "USD");

    /// <summary>Charged once per contractor per calendar month in which they were paid.</summary>
    public static readonly Money ContractorFee = new(49m, "USD");

    public const int PaymentTermsDays = 14;
}

/// <summary>
/// An invoice (or credit note) from Waypoint to the client organization, in the organization's billing currency.
/// Draft → issued → paid, or void. Numbers are assigned at issue time from a per-organization gap-free sequence.
/// </summary>
public sealed class ClientInvoice : TenantEntity
{
    public const string InvoiceSeries = "INV";
    public const string CreditNoteSeries = "CN";

    private ClientInvoice()
    {
    }

    public ClientInvoiceKind Kind { get; private set; }

    public ClientInvoiceStatus Status { get; private set; }

    /// <summary>"INV-0042" / "CN-0003". Null while draft.</summary>
    public string? Number { get; private set; }

    public long? Sequence { get; private set; }

    public string Currency { get; private set; } = "";

    public string Title { get; private set; } = "";

    public Money Total { get; private set; }

    public Money AmountPaid { get; private set; }

    /// <summary>Sum of credit notes issued against this invoice.</summary>
    public Money AmountCredited { get; private set; }

    public DateOnly? IssueDate { get; private set; }

    public DateOnly? DueDate { get; private set; }

    public DateTimeOffset? IssuedAt { get; private set; }

    public DateTimeOffset? PaidAt { get; private set; }

    public DateTimeOffset? VoidedAt { get; private set; }

    /// <summary>The payroll run this invoice funds. Unique: a run is invoiced exactly once.</summary>
    public Guid? PayrollRunId { get; private set; }

    /// <summary>For a credit note: the invoice it credits.</summary>
    public Guid? CreditedInvoiceId { get; private set; }

    public string? Notes { get; private set; }

    public string BillToName { get; private set; } = "";

    public string? BillToAddress { get; private set; }

    public string? BillToTaxId { get; private set; }

    /// <summary>What the client still owes. Zero for drafts, settled or void invoices, and for credit notes.</summary>
    public Money Outstanding => Kind == ClientInvoiceKind.Invoice && Status == ClientInvoiceStatus.Issued ? Total - AmountPaid - AmountCredited : Money.Zero(Currency);

    public bool IsOverdue(DateOnly today) => Kind == ClientInvoiceKind.Invoice && Status == ClientInvoiceStatus.Issued && DueDate is { } due && due < today;

    public static ClientInvoice CreateDraft(Guid organizationId, string currency, string title, string billToName, string? billToAddress, string? billToTaxId, Guid? payrollRunId = null)
    {
        var normalized = Currencies.Normalize(currency);
        var zero = Money.Zero(normalized);
        return new ClientInvoice
        {
            OrganizationId = organizationId,
            Kind = ClientInvoiceKind.Invoice,
            Status = ClientInvoiceStatus.Draft,
            Currency = normalized,
            Title = Guard.NotBlank(title, "Title", 200),
            Total = zero,
            AmountPaid = zero,
            AmountCredited = zero,
            PayrollRunId = payrollRunId,
            BillToName = Guard.NotBlank(billToName, "Bill-to name", 200),
            BillToAddress = billToAddress,
            BillToTaxId = billToTaxId,
        };
    }

    /// <summary>Adds a line while the document is a draft. The caller adds the returned line to the unit of work.</summary>
    public ClientInvoiceLine AddLine(ClientInvoiceLineKind kind, string description, decimal quantity, Money unitAmount, Money? sourceAmount = null, FxQuote? fx = null, Guid? payrollRunId = null, Guid? contractorInvoiceId = null, Guid? workerId = null, PayPeriod? feePeriod = null)
    {
        Guard.Against(Status != ClientInvoiceStatus.Draft, "invoice_issued", "An issued invoice cannot change. Issue a credit note instead.");
        Guard.Against(unitAmount.Currency != Currency, "currency_mismatch", $"Lines on this invoice must be in {Currency}.");
        Guard.Against(quantity <= 0m, "invalid_quantity", "Quantity must be greater than zero.");
        _lineCount++;
        var line = ClientInvoiceLine.Create(this, _lineCount, kind, description, quantity, unitAmount, sourceAmount, fx, payrollRunId, contractorInvoiceId, workerId, feePeriod);
        Total += line.Amount;
        return line;
    }

    public void Issue(string series, long sequence, DateOnly issueDate, DateOnly dueDate, DateTimeOffset now)
    {
        Guard.Against(Status != ClientInvoiceStatus.Draft, "invalid_transition", "Only a draft can be issued.");
        Guard.Against(Total.Amount <= 0m, "empty_invoice", "An invoice needs at least one line with an amount.");
        Guard.Against(sequence <= 0, "invalid_sequence", "Invoice numbers start at 1.");
        Guard.Against(dueDate < issueDate, "invalid_due_date", "The due date cannot be before the issue date.");
        Sequence = sequence;
        Number = FormatNumber(series, sequence);
        IssueDate = issueDate;
        DueDate = dueDate;
        IssuedAt = now;
        Status = ClientInvoiceStatus.Issued;
        Raise(new ClientInvoiceIssued(Id, Number, Kind, Total.Amount, Currency, dueDate));
    }

    /// <summary>Records money received. Returns the payment row for the caller to add to the unit of work.</summary>
    public ClientInvoicePayment RecordPayment(Money amount, DateOnly receivedOn, string reference, Guid? recordedByUserId, DateTimeOffset now)
    {
        Guard.Against(Kind != ClientInvoiceKind.Invoice, "not_payable", "Payments are recorded against invoices, not credit notes.");
        Guard.Against(Status != ClientInvoiceStatus.Issued, "invalid_transition",
            Status == ClientInvoiceStatus.Paid ? "This invoice is already paid in full." : "Payments can only be recorded against an issued invoice.");
        Guard.Against(amount.Currency != Currency, "currency_mismatch", $"This invoice is in {Currency}.");
        Guard.Against(amount.Amount <= 0m, "invalid_amount", "The amount must be greater than zero.");
        Guard.Against(amount.Rounded() != amount, "invalid_amount", $"{Currency} amounts cannot have that many decimal places.");
        Guard.Against(amount.Amount > Outstanding.Amount, "overpayment", $"Only {Outstanding} is outstanding on this invoice.");
        var payment = ClientInvoicePayment.Create(this, amount, receivedOn, reference, recordedByUserId);
        AmountPaid += amount;
        SettleIfNothingOutstanding(now);
        return payment;
    }

    /// <summary>Applies an issued credit note to this invoice.</summary>
    public void ApplyCredit(Money amount, DateTimeOffset now)
    {
        Guard.Against(Kind != ClientInvoiceKind.Invoice, "not_creditable", "Only invoices can be credited.");
        Guard.Against(Status != ClientInvoiceStatus.Issued, "invalid_transition", "Only an issued, unpaid invoice can be credited.");
        Guard.Against(amount.Currency != Currency, "currency_mismatch", $"This invoice is in {Currency}.");
        Guard.Against(amount.Amount <= 0m, "invalid_amount", "The amount must be greater than zero.");
        Guard.Against(amount.Amount > Outstanding.Amount, "over_credit", $"Only {Outstanding} is outstanding on this invoice.");
        AmountCredited += amount;
        if (AmountCredited == Total)
        {
            Status = ClientInvoiceStatus.Void;
            VoidedAt = now;
            Raise(new ClientInvoiceVoided(Id, Number!));
        }
        else
        {
            SettleIfNothingOutstanding(now);
        }
    }

    /// <summary>Builds the credit note document for <paramref name="amount"/> of this invoice. It still has to be issued and applied.</summary>
    public (ClientInvoice CreditNote, ClientInvoiceLine Line) DraftCreditNote(Money amount, string reason)
    {
        Guard.Against(Kind != ClientInvoiceKind.Invoice || Status != ClientInvoiceStatus.Issued, "invalid_transition", "Only an issued, unpaid invoice can be credited.");
        Guard.Against(amount.Rounded() != amount, "invalid_amount", $"{Currency} amounts cannot have that many decimal places.");
        var note = new ClientInvoice
        {
            OrganizationId = OrganizationId,
            Kind = ClientInvoiceKind.CreditNote,
            Status = ClientInvoiceStatus.Draft,
            Currency = Currency,
            Title = $"Credit note for {Number}",
            Total = Money.Zero(Currency),
            AmountPaid = Money.Zero(Currency),
            AmountCredited = Money.Zero(Currency),
            CreditedInvoiceId = Id,
            Notes = Guard.NotBlank(reason, "Reason", 500),
            BillToName = BillToName,
            BillToAddress = BillToAddress,
            BillToTaxId = BillToTaxId,
        };
        var line = note.AddLine(ClientInvoiceLineKind.Credit, $"Credit against {Number}: {note.Notes}", 1m, amount);
        return (note, line);
    }

    public void EnsureDeletable() =>
        Guard.Against(Status != ClientInvoiceStatus.Draft, "invoice_issued", "An issued invoice cannot be deleted. Issue a credit note instead.");

    public static string FormatNumber(string series, long sequence) => $"{series}-{sequence.ToString("D4", CultureInfo.InvariantCulture)}";

    private int _lineCount;

    private void SettleIfNothingOutstanding(DateTimeOffset now)
    {
        if (Total - AmountPaid - AmountCredited == Money.Zero(Currency))
        {
            Status = ClientInvoiceStatus.Paid;
            PaidAt = now;
            Raise(new ClientInvoicePaid(Id, Number!, Total.Amount, Currency));
        }
    }
}

public sealed class ClientInvoiceLine : TenantEntity
{
    private ClientInvoiceLine()
    {
    }

    public Guid ClientInvoiceId { get; private set; }

    public int Sequence { get; private set; }

    public ClientInvoiceLineKind Kind { get; private set; }

    public string Description { get; private set; } = "";

    public decimal Quantity { get; private set; }

    public Money UnitAmount { get; private set; }

    public Money Amount { get; private set; }

    /// <summary>What was converted, in its original currency (equal to <see cref="Amount"/> when nothing was converted).</summary>
    public Money SourceAmount { get; private set; }

    /// <summary>The rate captured at the moment of conversion: 1 unit of the source currency = this many billing-currency units.</summary>
    public decimal FxRate { get; private set; }

    public DateOnly? FxEffectiveFrom { get; private set; }

    public string? FxSource { get; private set; }

    public Guid? PayrollRunId { get; private set; }

    public Guid? ContractorInvoiceId { get; private set; }

    /// <summary>For per-contractor fees: who, and for which month, so the fee is charged once.</summary>
    public Guid? WorkerId { get; private set; }

    public int? FeeYear { get; private set; }

    public int? FeeMonth { get; private set; }

    internal static ClientInvoiceLine Create(ClientInvoice invoice, int sequence, ClientInvoiceLineKind kind, string description, decimal quantity, Money unitAmount, Money? sourceAmount, FxQuote? fx, Guid? payrollRunId, Guid? contractorInvoiceId, Guid? workerId, PayPeriod? feePeriod)
    {
        var amount = (unitAmount * quantity).Rounded();
        return new ClientInvoiceLine
        {
            OrganizationId = invoice.OrganizationId,
            ClientInvoiceId = invoice.Id,
            Sequence = sequence,
            Kind = kind,
            Description = Guard.NotBlank(description, "Description", 300),
            Quantity = quantity,
            UnitAmount = unitAmount,
            Amount = amount,
            SourceAmount = sourceAmount ?? amount,
            FxRate = fx?.Rate ?? 1m,
            FxEffectiveFrom = fx?.EffectiveFrom,
            FxSource = fx?.Source,
            PayrollRunId = payrollRunId,
            ContractorInvoiceId = contractorInvoiceId,
            WorkerId = workerId,
            FeeYear = feePeriod?.Year,
            FeeMonth = feePeriod?.Month,
        };
    }
}

/// <summary>Money received from the client against an invoice. (Invoice, reference) is unique, so recording the same bank transfer twice is rejected.</summary>
public sealed class ClientInvoicePayment : TenantEntity
{
    private ClientInvoicePayment()
    {
    }

    public Guid ClientInvoiceId { get; private set; }

    public Money Amount { get; private set; }

    public DateOnly ReceivedOn { get; private set; }

    /// <summary>The bank or remittance reference. Doubles as the idempotency key.</summary>
    public string Reference { get; private set; } = "";

    public Guid? RecordedByUserId { get; private set; }

    internal static ClientInvoicePayment Create(ClientInvoice invoice, Money amount, DateOnly receivedOn, string reference, Guid? recordedByUserId) => new()
    {
        OrganizationId = invoice.OrganizationId,
        ClientInvoiceId = invoice.Id,
        Amount = amount,
        ReceivedOn = receivedOn,
        Reference = Guard.NotBlank(reference, "Reference", 80),
        RecordedByUserId = recordedByUserId,
    };
}

/// <summary>
/// The last number handed out in one series ("INV", "CN") for one organization. Incremented with a single atomic
/// statement inside the issuing transaction; the row lock it takes is what makes the sequence gap-free and collision-free.
/// </summary>
public sealed class InvoiceCounter : TenantEntity
{
    private InvoiceCounter()
    {
    }

    public string Series { get; private set; } = "";

    public long LastNumber { get; private set; }
}
