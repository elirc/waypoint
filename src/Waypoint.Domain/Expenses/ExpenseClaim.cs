using Waypoint.Domain.Common;

namespace Waypoint.Domain.Expenses;

public enum ExpenseCategory
{
    Travel,
    Accommodation,
    Meals,
    Equipment,
    Software,
    Training,
    Other,
}

public enum ExpenseClaimStatus
{
    Submitted,
    Approved,
    Rejected,
    Withdrawn,
    /// <summary>Included in a finalised payroll run. Terminal.</summary>
    Reimbursed,
}

public sealed record ExpenseClaimSubmitted(Guid ClaimId, Guid WorkerId, ExpenseCategory Category, decimal Amount, string Currency, bool Resubmission) : IDomainEvent
{
    public string EventType => "expense_claim.submitted";
}

public sealed record ExpenseClaimApproved(Guid ClaimId, Guid WorkerId, decimal ReimbursementAmount, string ReimbursementCurrency) : IDomainEvent
{
    public string EventType => "expense_claim.approved";
}

public sealed record ExpenseClaimRejected(Guid ClaimId, Guid WorkerId, string Reason) : IDomainEvent
{
    public string EventType => "expense_claim.rejected";
}

public sealed record ExpenseClaimReimbursed(Guid ClaimId, Guid WorkerId, Guid PayrollRunId) : IDomainEvent
{
    public string EventType => "expense_claim.reimbursed";
}

/// <summary>The organization's spending limit for one category, per claim, in one currency (normally the billing currency).</summary>
public sealed class ExpenseLimit : TenantEntity
{
    private ExpenseLimit()
    {
    }

    public ExpenseCategory Category { get; private set; }

    public Money Limit { get; private set; }

    public static ExpenseLimit Create(Guid organizationId, ExpenseCategory category, Money limit)
    {
        var entity = new ExpenseLimit { OrganizationId = organizationId, Category = category };
        entity.Change(limit);
        return entity;
    }

    public void Change(Money limit)
    {
        Guard.Against(limit.Amount <= 0m, "invalid_limit", "A limit must be greater than zero. Remove the limit to allow any amount.");
        Limit = limit.Rounded();
    }
}

/// <summary>
/// Rough exchange rates (US dollars per unit) used ONLY to screen a claim against a policy limit and to suggest a
/// rate to the approver. They never move money: the rate that converts a reimbursement is the one the approver
/// confirms, and it is stored on the claim. ILLUSTRATIVE figures.
/// </summary>
public static class IndicativeRates
{
    private static readonly Dictionary<string, decimal> UsdPerUnit = new(StringComparer.Ordinal)
    {
        ["USD"] = 1m, ["EUR"] = 1.08m, ["GBP"] = 1.27m, ["CAD"] = 0.73m, ["AUD"] = 0.66m, ["SGD"] = 0.74m,
        ["INR"] = 0.012m, ["PHP"] = 0.0175m, ["BRL"] = 0.18m, ["MXN"] = 0.055m, ["NGN"] = 0.00065m, ["ZAR"] = 0.054m,
        ["PLN"] = 0.25m, ["CHF"] = 1.13m, ["SEK"] = 0.095m, ["AED"] = 0.2723m, ["JPY"] = 0.0066m, ["KRW"] = 0.00073m,
        ["KWD"] = 3.25m,
    };

    /// <summary>Units of <paramref name="to"/> per one unit of <paramref name="from"/>, to 8 decimal places.</summary>
    public static decimal Rate(string from, string to)
    {
        var source = Currencies.Normalize(from);
        var target = Currencies.Normalize(to);
        return source == target ? 1m : Math.Round(UsdPerUnit[source] / UsdPerUnit[target], 8, MidpointRounding.AwayFromZero);
    }

    public static Money Convert(Money amount, string to) => amount.ConvertTo(to, Rate(amount.Currency, to));
}

/// <summary>
/// Money a worker spent on the company's behalf and wants back. Approved claims are repaid through payroll,
/// in the worker's pay currency, at the FX rate the approver confirmed (stored here so the conversion can be audited).
/// </summary>
public sealed class ExpenseClaim : TenantEntity
{
    public const int MaxAgeDays = 90;

    private ExpenseClaim()
    {
    }

    public Guid WorkerId { get; private set; }

    public ExpenseCategory Category { get; private set; }

    public DateOnly ExpenseDate { get; private set; }

    /// <summary>What was spent, in the currency it was spent in.</summary>
    public Money Amount { get; private set; }

    public string Description { get; private set; } = "";

    public Guid? ReceiptFileId { get; private set; }

    /// <summary>True if the amount was above the category limit when (re)submitted. A justification is then mandatory.</summary>
    public bool OverLimit { get; private set; }

    public string? Justification { get; private set; }

    public ExpenseClaimStatus Status { get; private set; }

    public DateTimeOffset SubmittedAt { get; private set; }

    /// <summary>1 for a first submission; grows each time a rejected claim is corrected and sent again.</summary>
    public int SubmissionCount { get; private set; }

    public Guid? DecidedByUserId { get; private set; }

    public string? DecidedByName { get; private set; }

    public DateTimeOffset? DecidedAt { get; private set; }

    public string? RejectionReason { get; private set; }

    /// <summary>Units of pay currency per one unit of claim currency. 0 until approved.</summary>
    public decimal FxRate { get; private set; }

    /// <summary>The amount payroll will repay, in the worker's pay currency. Zero until approved.</summary>
    public Money Reimbursement { get; private set; }

    /// <summary>The date the claim became payable; it decides which pay period picks it up.</summary>
    public DateOnly? ApprovedOn { get; private set; }

    public Guid? PayrollRunId { get; private set; }

    public DateTimeOffset? ReimbursedAt { get; private set; }

    public static ExpenseClaim Submit(
        Guid organizationId,
        Guid workerId,
        ExpenseCategory category,
        DateOnly expenseDate,
        Money amount,
        string description,
        Guid? receiptFileId,
        decimal? limitInClaimCurrency,
        string? justification,
        DateOnly today,
        DateTimeOffset now)
    {
        var claim = new ExpenseClaim
        {
            OrganizationId = organizationId,
            WorkerId = workerId,
            Status = ExpenseClaimStatus.Submitted,
            Reimbursement = Money.Zero(amount.Currency),
        };
        claim.Apply(category, expenseDate, amount, description, receiptFileId, limitInClaimCurrency, justification, today, now);
        claim.Raise(new ExpenseClaimSubmitted(claim.Id, workerId, category, claim.Amount.Amount, claim.Amount.Currency, false));
        return claim;
    }

    /// <summary>A rejected claim can be corrected and sent again; it keeps its id and history.</summary>
    public void Resubmit(ExpenseCategory category, DateOnly expenseDate, Money amount, string description, Guid? receiptFileId, decimal? limitInClaimCurrency, string? justification, DateOnly today, DateTimeOffset now)
    {
        Guard.Against(Status != ExpenseClaimStatus.Rejected, "invalid_transition", $"Only a rejected claim can be resubmitted (this one is {Status}).");
        Apply(category, expenseDate, amount, description, receiptFileId ?? ReceiptFileId, limitInClaimCurrency, justification, today, now);
        Status = ExpenseClaimStatus.Submitted;
        DecidedByUserId = null;
        DecidedByName = null;
        DecidedAt = null;
        Raise(new ExpenseClaimSubmitted(Id, WorkerId, category, Amount.Amount, Amount.Currency, true));
    }

    /// <param name="payCurrency">The worker's pay currency: what payroll will repay in.</param>
    /// <param name="fxRate">Units of <paramref name="payCurrency"/> per one unit of the claim currency. Must be 1 when the currencies match.</param>
    public void Approve(Guid? userId, string approverName, string payCurrency, decimal fxRate, DateOnly today, DateTimeOffset now)
    {
        Guard.Against(Status != ExpenseClaimStatus.Submitted, "invalid_transition", $"Only a submitted claim can be approved (this one is {Status}).");
        var target = Currencies.Normalize(payCurrency);
        Guard.Against(fxRate <= 0m, "invalid_fx_rate", "The exchange rate must be greater than zero.");
        Guard.Against(target == Amount.Currency && fxRate != 1m, "invalid_fx_rate", "The claim is already in the pay currency, so the rate must be 1.");
        var reimbursement = Amount.ConvertTo(target, fxRate);
        Guard.Against(reimbursement.Amount <= 0m, "invalid_fx_rate", "That rate converts the claim to nothing. Check the direction of the rate.");
        // Every guard has passed: only now does the claim change (a failed approval must leave it exactly as it was).
        Status = ExpenseClaimStatus.Approved;
        FxRate = fxRate;
        Reimbursement = reimbursement;
        ApprovedOn = today;
        Decide(userId, approverName, now);
        RejectionReason = null;
        Raise(new ExpenseClaimApproved(Id, WorkerId, Reimbursement.Amount, Reimbursement.Currency));
    }

    public void Reject(Guid? userId, string approverName, string reason, DateTimeOffset now)
    {
        Guard.Against(Status != ExpenseClaimStatus.Submitted, "invalid_transition", $"Only a submitted claim can be rejected (this one is {Status}).");
        RejectionReason = Guard.NotBlank(reason, "Reason", 500);
        Status = ExpenseClaimStatus.Rejected;
        Decide(userId, approverName, now);
        Raise(new ExpenseClaimRejected(Id, WorkerId, RejectionReason));
    }

    public void Withdraw()
    {
        Guard.Against(Status is not (ExpenseClaimStatus.Submitted or ExpenseClaimStatus.Rejected), "invalid_transition", $"A claim that is {Status} cannot be withdrawn.");
        Status = ExpenseClaimStatus.Withdrawn;
    }

    /// <summary>Called when a finalised payroll run repaid the claim. Idempotent for the same run; a second run is refused.</summary>
    public void MarkReimbursed(Guid payrollRunId, DateTimeOffset now)
    {
        if (Status == ExpenseClaimStatus.Reimbursed && PayrollRunId == payrollRunId)
        {
            return;
        }

        Guard.Against(Status != ExpenseClaimStatus.Approved, "invalid_transition",
            Status == ExpenseClaimStatus.Reimbursed ? "This claim was already reimbursed in another payroll run." : $"Only an approved claim can be reimbursed (this one is {Status}).");
        Status = ExpenseClaimStatus.Reimbursed;
        PayrollRunId = payrollRunId;
        ReimbursedAt = now;
        Raise(new ExpenseClaimReimbursed(Id, WorkerId, payrollRunId));
    }

    private void Apply(ExpenseCategory category, DateOnly expenseDate, Money amount, string description, Guid? receiptFileId, decimal? limitInClaimCurrency, string? justification, DateOnly today, DateTimeOffset now)
    {
        Guard.Against(amount.Amount <= 0m, "invalid_amount", "The amount must be greater than zero.");
        Guard.Against(amount != amount.Rounded(), "invalid_amount", $"{amount.Currency} amounts have {Currencies.DecimalPlaces(amount.Currency)} decimal places.");
        Guard.Against(expenseDate > today, "invalid_date", "The expense date cannot be in the future.");
        Guard.Against(expenseDate < today.AddDays(-MaxAgeDays), "too_old", $"Expenses must be claimed within {MaxAgeDays} days.");
        var trimmedJustification = string.IsNullOrWhiteSpace(justification) ? null : justification.Trim();
        Guard.Against(trimmedJustification is { Length: > 500 }, "too_long", "The justification must be 500 characters or fewer.");
        var overLimit = limitInClaimCurrency is { } limit && amount.Amount > limit;
        Guard.Against(overLimit && trimmedJustification is null, "justification_required", "This claim is above the policy limit and needs a justification.");

        Category = category;
        ExpenseDate = expenseDate;
        Amount = amount;
        Description = Guard.NotBlank(description, "Description", 300);
        ReceiptFileId = receiptFileId;
        OverLimit = overLimit;
        Justification = trimmedJustification;
        SubmittedAt = now;
        SubmissionCount++;
    }

    private void Decide(Guid? userId, string name, DateTimeOffset now)
    {
        DecidedByUserId = userId;
        DecidedByName = name.Length > 160 ? name[..160] : name;
        DecidedAt = now;
    }
}
