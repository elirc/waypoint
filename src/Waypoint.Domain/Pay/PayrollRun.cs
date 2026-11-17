using Waypoint.Domain.Common;
using Waypoint.Domain.Countries;

namespace Waypoint.Domain.Pay;

public enum PayrollRunStatus
{
    /// <summary>Created, or sent back: inputs may change, figures (if any) are stale.</summary>
    Draft,
    /// <summary>Payslips exist and match the inputs as of <see cref="PayrollRun.CalculatedAt"/>.</summary>
    Calculated,
    /// <summary>Submitted by the preparer; waiting for a second person.</summary>
    PendingApproval,
    /// <summary>Final. Payslips are immutable, the client has been invoiced, inputs are marked as included.</summary>
    Approved,
    /// <summary>Every net-pay payment has succeeded.</summary>
    Paid,
}

public sealed record PayrollRunSubmitted(Guid PayrollRunId, string CountryCode, int Year, int Month, Guid SubmittedByUserId) : IDomainEvent
{
    public string EventType => "payroll_run.submitted";
}

public sealed record PayrollRunRejected(Guid PayrollRunId, string CountryCode, int Year, int Month, string Reason) : IDomainEvent
{
    public string EventType => "payroll_run.rejected";
}

public sealed record PayrollRunApproved(Guid PayrollRunId, string CountryCode, int Year, int Month, int EmployeeCount, decimal TotalCost, string Currency, Guid ApprovedByUserId) : IDomainEvent
{
    public string EventType => "payroll_run.approved";
}

/// <summary>Asks the payment processor (an outbox subscriber) to send every pending net-pay payment of the run.</summary>
public sealed record PayrollRunPayoutRequested(Guid PayrollRunId) : IDomainEvent
{
    public string EventType => "payroll_run.payout_requested";
}

public sealed record PayrollRunPaid(Guid PayrollRunId, string CountryCode, int Year, int Month) : IDomainEvent
{
    public string EventType => "payroll_run.paid";
}

/// <summary>
/// One payroll for one organization, country and month. The aggregate that owns the approval state machine:
/// draft → calculated → pending approval → approved → paid, with "reject" and "invalidate" leading back to draft.
/// Concurrency: every transition changes this row, so the <c>Version</c> token (xmin) makes simultaneous
/// approve/recalculate/reject attempts fail instead of interleaving.
/// </summary>
public sealed class PayrollRun : TenantEntity
{
    private PayrollRun()
    {
    }

    public string CountryCode { get; private set; } = "";

    public string Currency { get; private set; } = "";

    public int Year { get; private set; }

    public int Month { get; private set; }

    public DateOnly PeriodStart { get; private set; }

    public DateOnly PeriodEnd { get; private set; }

    public DateOnly PayDate { get; private set; }

    public PayrollRunStatus Status { get; private set; }

    public int EmployeeCount { get; private set; }

    public Money TotalGross { get; private set; }

    public Money TotalNet { get; private set; }

    public Money TotalEmployerContributions { get; private set; }

    /// <summary>Gross + reimbursements + employer contributions: what the client must fund.</summary>
    public Money TotalCost { get; private set; }

    public DateTimeOffset? CalculatedAt { get; private set; }

    public Guid? SubmittedByUserId { get; private set; }

    public DateTimeOffset? SubmittedAt { get; private set; }

    public Guid? ApprovedByUserId { get; private set; }

    public DateTimeOffset? ApprovedAt { get; private set; }

    /// <summary>True when the owner approved a run they submitted themselves (the documented four-eyes exception).</summary>
    public bool FourEyesOverridden { get; private set; }

    /// <summary>Why the run is back in draft: the approver's rejection reason or an automatic invalidation note.</summary>
    public string? ReturnedReason { get; private set; }

    public DateTimeOffset? ReturnedAt { get; private set; }

    public DateTimeOffset? PayoutRequestedAt { get; private set; }

    public DateTimeOffset? PaidAt { get; private set; }

    /// <summary>Captured at approval and never recomputed: the rate that turned <see cref="TotalCost"/> into the client's billing currency.</summary>
    public string? BillingCurrency { get; private set; }

    public decimal? BillingFxRate { get; private set; }

    public Guid? ClientInvoiceId { get; private set; }

    public PayPeriod Period => new(Year, Month);

    public bool IsFinal => Status is PayrollRunStatus.Approved or PayrollRunStatus.Paid;

    public static PayrollRun Create(Guid organizationId, CountryProfile country, PayPeriod period)
    {
        Guard.Against(!country.EorSupported, "unsupported_country", $"Payroll is not available in {country.Name}.");
        var zero = Money.Zero(country.Currency);
        return new PayrollRun
        {
            OrganizationId = organizationId,
            CountryCode = country.Code,
            Currency = country.Currency,
            Year = period.Year,
            Month = period.Month,
            PeriodStart = period.Start,
            PeriodEnd = period.End,
            PayDate = PayrollCalendar.PayDate(period),
            Status = PayrollRunStatus.Draft,
            TotalGross = zero,
            TotalNet = zero,
            TotalEmployerContributions = zero,
            TotalCost = zero,
        };
    }

    /// <summary>Guard for anything that changes the run's inputs (adjustments): only before submission.</summary>
    public void EnsureInputsEditable() =>
        Guard.Against(Status is not (PayrollRunStatus.Draft or PayrollRunStatus.Calculated), "run_not_editable",
            Status == PayrollRunStatus.PendingApproval
                ? "This run is waiting for approval. Reject it first to change its inputs."
                : "An approved payroll run cannot change. Add a correction to the next run instead.");

    /// <summary>The inputs changed, so existing payslips no longer match: back to draft until recalculated.</summary>
    public void Invalidate(string reason, DateTimeOffset now)
    {
        Guard.Against(IsFinal, "run_final", "An approved payroll run cannot change. Add a correction to the next run instead.");
        var note = Guard.NotBlank(reason, "Reason", 500); // every guard before the first assignment: a failed call must change nothing
        Status = PayrollRunStatus.Draft;
        ReturnedReason = note;
        ReturnedAt = now;
        SubmittedByUserId = null;
        SubmittedAt = null;
    }

    /// <summary>Records the outcome of a (re)calculation. Allowed until approval; a submitted run drops back to "calculated" and must be resubmitted.</summary>
    public void RecordCalculation(int employeeCount, Money totalGross, Money totalNet, Money totalEmployerContributions, Money totalCost, DateTimeOffset now)
    {
        Guard.Against(IsFinal, "run_final", "An approved payroll run cannot be recalculated. Add a correction to the next run instead.");
        Guard.Against(employeeCount < 0, "invalid_count", "Employee count cannot be negative.");
        EmployeeCount = employeeCount;
        TotalGross = InRunCurrency(totalGross);
        TotalNet = InRunCurrency(totalNet);
        TotalEmployerContributions = InRunCurrency(totalEmployerContributions);
        TotalCost = InRunCurrency(totalCost);
        CalculatedAt = now;
        Status = PayrollRunStatus.Calculated;
        SubmittedByUserId = null;
        SubmittedAt = null;
    }

    public void Submit(Guid userId, bool anyNegativeNetPay, DateTimeOffset now)
    {
        Guard.Against(Status != PayrollRunStatus.Calculated, "invalid_transition",
            Status == PayrollRunStatus.Draft ? "Calculate the run before submitting it." : $"A run that is {Describe(Status)} cannot be submitted.");
        Guard.Against(EmployeeCount == 0, "empty_run", "There is nobody to pay in this run.");
        Guard.Against(anyNegativeNetPay, "negative_net_pay", "At least one payslip has negative net pay. Reduce the deductions before submitting.");
        Status = PayrollRunStatus.PendingApproval;
        SubmittedByUserId = userId;
        SubmittedAt = now;
        ReturnedReason = null;
        ReturnedAt = null;
        Raise(new PayrollRunSubmitted(Id, CountryCode, Year, Month, userId));
    }

    /// <summary>
    /// Four-eyes: the approver must be a different person from the submitter. The single exception is the
    /// organization's owner (a one-person finance team must still be able to pay people); it is recorded on the run.
    /// </summary>
    public void Approve(Guid userId, bool approverIsOwner, DateTimeOffset now)
    {
        Guard.Against(Status != PayrollRunStatus.PendingApproval, "invalid_transition", $"A run that is {Describe(Status)} cannot be approved.");
        var sameAsSubmitter = SubmittedByUserId == userId;
        Guard.Against(sameAsSubmitter && !approverIsOwner, "four_eyes", "You submitted this run, so someone else has to approve it.");
        Status = PayrollRunStatus.Approved;
        ApprovedByUserId = userId;
        ApprovedAt = now;
        FourEyesOverridden = sameAsSubmitter;
        Raise(new PayrollRunApproved(Id, CountryCode, Year, Month, EmployeeCount, TotalCost.Amount, Currency, userId));
    }

    public void Reject(string reason, DateTimeOffset now)
    {
        Guard.Against(Status != PayrollRunStatus.PendingApproval, "invalid_transition", $"A run that is {Describe(Status)} cannot be rejected.");
        var rejection = Guard.NotBlank(reason, "Reason", 500); // validate first, then mutate
        Status = PayrollRunStatus.Draft;
        ReturnedReason = rejection;
        ReturnedAt = now;
        SubmittedByUserId = null;
        SubmittedAt = null;
        Raise(new PayrollRunRejected(Id, CountryCode, Year, Month, ReturnedReason));
    }

    /// <summary>Stores the client invoice and the FX rate used for it. Set once, at approval.</summary>
    public void CaptureBilling(Guid clientInvoiceId, string billingCurrency, decimal fxRate)
    {
        Guard.Against(Status != PayrollRunStatus.Approved, "invalid_transition", "Billing is captured when the run is approved.");
        Guard.Against(ClientInvoiceId is not null, "already_billed", "This run has already been invoiced.");
        Guard.Against(fxRate <= 0m, "invalid_fx_rate", "FX rate must be positive.");
        ClientInvoiceId = clientInvoiceId;
        BillingCurrency = Currencies.Normalize(billingCurrency);
        BillingFxRate = fxRate;
    }

    /// <summary>Asks for the net-pay payments to be sent. Repeatable: a retry after failures raises the request again.</summary>
    public void RequestPayout(DateTimeOffset now)
    {
        Guard.Against(Status != PayrollRunStatus.Approved, "invalid_transition",
            Status == PayrollRunStatus.Paid ? "This run has already been paid." : "Only an approved run can be paid.");
        PayoutRequestedAt = now;
        Raise(new PayrollRunPayoutRequested(Id));
    }

    public void MarkPaid(DateTimeOffset now)
    {
        if (Status == PayrollRunStatus.Paid)
        {
            return; // Idempotent: the payout handler may run more than once.
        }

        Guard.Against(Status != PayrollRunStatus.Approved, "invalid_transition", "Only an approved run can be marked as paid.");
        Status = PayrollRunStatus.Paid;
        PaidAt = now;
        Raise(new PayrollRunPaid(Id, CountryCode, Year, Month));
    }

    private Money InRunCurrency(Money amount)
    {
        Guard.Against(amount.Currency != Currency, "currency_mismatch", $"Payroll for {CountryCode} is in {Currency}, not {amount.Currency}.");
        return amount.Rounded();
    }

    private static string Describe(PayrollRunStatus status) => status switch
    {
        PayrollRunStatus.PendingApproval => "pending approval",
        _ => status.ToString().ToLowerInvariant(),
    };
}

public enum PayrollAdjustmentKind
{
    /// <summary>Taxable one-off pay.</summary>
    Bonus,
    /// <summary>Taxable recurring-style extra (entered per run).</summary>
    Allowance,
    /// <summary>Taken from net pay (advance recovery, correction of an overpayment).</summary>
    Deduction,
    /// <summary>Non-taxable repayment.</summary>
    Reimbursement,
}

/// <summary>
/// A manual input on one run for one worker. Corrections to an approved payslip are made with these, on a later run —
/// never by editing the old payslip.
/// </summary>
public sealed class PayrollAdjustment : TenantEntity
{
    public const string SourceType = "payroll_adjustment";

    private PayrollAdjustment()
    {
    }

    public Guid PayrollRunId { get; private set; }

    public Guid WorkerId { get; private set; }

    public PayrollAdjustmentKind Kind { get; private set; }

    public Money Amount { get; private set; }

    public string Description { get; private set; } = "";

    public Guid? CreatedByUserId { get; private set; }

    public static PayrollAdjustment Create(PayrollRun run, Guid workerId, PayrollAdjustmentKind kind, Money amount, string description, Guid? createdByUserId)
    {
        run.EnsureInputsEditable();
        Guard.Against(amount.Currency != run.Currency, "currency_mismatch", $"Adjustments on this run must be in {run.Currency}.");
        Guard.Against(amount.Amount <= 0m, "invalid_amount", "The amount must be greater than zero.");
        Guard.Against(amount.Rounded() != amount, "invalid_amount", $"{run.Currency} amounts cannot have that many decimal places.");
        return new PayrollAdjustment
        {
            OrganizationId = run.OrganizationId,
            PayrollRunId = run.Id,
            WorkerId = workerId,
            Kind = kind,
            Amount = amount,
            Description = Guard.NotBlank(description, "Description", 200),
            CreatedByUserId = createdByUserId,
        };
    }

    public PayItem ToPayItem() => new(
        Kind switch
        {
            PayrollAdjustmentKind.Deduction => PayItemKind.Deduction,
            PayrollAdjustmentKind.Reimbursement => PayItemKind.Reimbursement,
            _ => PayItemKind.Earning,
        },
        Kind.ToString().ToUpperInvariant(),
        Description,
        Amount.Amount,
        0m,
        SourceType,
        Id);
}

/// <summary>
/// Snapshot of one input pulled from another module (through the payroll-input seam) when the run was calculated.
/// It is what the payslips were computed from, so it is what gets marked as "included" at approval — not whatever
/// the providers happen to return later.
/// </summary>
public sealed class PayrollRunInput : TenantEntity
{
    private PayrollRunInput()
    {
    }

    public Guid PayrollRunId { get; private set; }

    public Guid WorkerId { get; private set; }

    public PayItemKind Kind { get; private set; }

    public string Code { get; private set; } = "";

    public string Description { get; private set; } = "";

    /// <summary>The amount as the provider reported it (possibly in another currency).</summary>
    public Money OriginalAmount { get; private set; }

    /// <summary>The amount in the run's currency, converted with <see cref="FxRate"/> at calculation time.</summary>
    public Money Amount { get; private set; }

    public decimal FxRate { get; private set; }

    public decimal Quantity { get; private set; }

    public string SourceType { get; private set; } = "";

    public Guid SourceId { get; private set; }

    /// <summary>Which provider returned it, so approval can hand each provider exactly its own inputs.</summary>
    public string ProviderKey { get; private set; } = "";

    public static PayrollRunInput Create(PayrollRun run, Guid workerId, PayItemKind kind, string code, string description, Money originalAmount, Money amount, decimal fxRate, decimal quantity, string sourceType, Guid sourceId, string providerKey)
    {
        Guard.Against(amount.Currency != run.Currency, "currency_mismatch", $"Inputs on this run must be converted to {run.Currency}.");
        return new PayrollRunInput
        {
            OrganizationId = run.OrganizationId,
            PayrollRunId = run.Id,
            WorkerId = workerId,
            Kind = kind,
            Code = Guard.NotBlank(code, "Code", 60),
            Description = Guard.NotBlank(description, "Description", 200),
            OriginalAmount = originalAmount,
            Amount = amount,
            FxRate = fxRate,
            Quantity = quantity,
            SourceType = Guard.NotBlank(sourceType, "Source type", 60),
            SourceId = sourceId,
            ProviderKey = providerKey.Length > 200 ? providerKey[..200] : providerKey,
        };
    }

    public PayItem ToPayItem() => new(Kind, Code, Description, Amount.Amount, Quantity, SourceType, SourceId);
}
