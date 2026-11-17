using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Waypoint.Application.Abstractions;
using Waypoint.Application.Common;
using Waypoint.Application.Reporting;
using Waypoint.Domain.Common;
using Waypoint.Domain.Expenses;
using Waypoint.Domain.Identity;
using Waypoint.Domain.Platform;
using Waypoint.Domain.Workforce;

namespace Waypoint.Application.Expenses;

public sealed record ExpenseClaimDto(
    Guid Id, Guid WorkerId, string WorkerName, ExpenseCategory Category, DateOnly ExpenseDate, Money Amount, string Description,
    Guid? ReceiptFileId, bool OverLimit, string? Justification, ExpenseClaimStatus Status, DateTimeOffset SubmittedAt, int SubmissionCount,
    string? DecidedByName, DateTimeOffset? DecidedAt, string? RejectionReason, decimal FxRate, Money Reimbursement, bool PossibleDuplicate);

public sealed record ExpenseLimitDto(ExpenseCategory Category, decimal? Amount, string Currency);

/// <param name="PayCurrency">What payroll will repay in.</param>
/// <param name="SuggestedRate">Indicative units of pay currency per unit of claim currency — a starting point for the approver, not a quote.</param>
public sealed record ExpenseClaimDetailDto(
    ExpenseClaimDto Claim, string PayCurrency, decimal SuggestedRate, IReadOnlyList<ExpenseClaimDto> Duplicates,
    ExpenseLimitDto? Limit, string? ReceiptFileName, bool CanDecide, bool IsOwner);

public sealed record MyExpensesDto(bool Eligible, string? IneligibleReason, string PayCurrency, PagedResult<ExpenseClaimDto> Claims, IReadOnlyList<ExpenseLimitDto> Limits);

/// <summary>A receipt as it arrives from a form post. The use case, not the page, decides whether it is acceptable.</summary>
public sealed record ReceiptUpload(Stream Content, string FileName, string ContentType);

internal static class ExpenseRules
{
    public const string ReceiptPurpose = "expense_receipt";

    public static readonly IReadOnlySet<string> ReceiptTypes = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "application/pdf", "image/png", "image/jpeg" };

    /// <summary>Reimbursement runs through payroll, so only people on payroll can claim.</summary>
    public static string? IneligibilityReason(Worker worker) =>
        worker.Type != WorkerType.EorEmployee ? "Expense claims are repaid through payroll, so they are for employees. As a contractor, add expenses to your invoice."
        : worker.Status is not (WorkerStatus.Active or WorkerStatus.Offboarding) ? "Expenses open once your engagement is active."
        : null;

    public static async Task<IReadOnlyList<ExpenseLimitDto>> LimitsAsync(IAppDb db, Guid organizationId, CancellationToken ct)
    {
        var billingCurrency = await db.Set<Organization>().Where(o => o.Id == organizationId).Select(o => o.BillingCurrency).FirstAsync(ct);
        var saved = await db.Set<ExpenseLimit>().ToListAsync(ct); // at most one row per category
        return Enum.GetValues<ExpenseCategory>()
            .Select(category => saved.FirstOrDefault(l => l.Category == category) is { } limit
                ? new ExpenseLimitDto(category, limit.Limit.Amount, limit.Limit.Currency)
                : new ExpenseLimitDto(category, null, billingCurrency))
            .ToList();
    }

    /// <summary>The category limit expressed in the claim's currency (indicative rate), or null when the category has no limit.</summary>
    public static decimal? LimitIn(string claimCurrency, IReadOnlyList<ExpenseLimitDto> limits, ExpenseCategory category) =>
        limits.FirstOrDefault(l => l.Category == category) is { Amount: { } amount } limit
            ? IndicativeRates.Convert(new Money(amount, limit.Currency), claimCurrency).Amount
            : null;

    public static IQueryable<ExpenseClaimDto> Project(IAppDb db, IQueryable<ClaimRow> rows) => rows.Select(x => new ExpenseClaimDto(
        x.Claim.Id, x.Worker.Id, x.Worker.FirstName + " " + x.Worker.LastName, x.Claim.Category, x.Claim.ExpenseDate, x.Claim.Amount, x.Claim.Description,
        x.Claim.ReceiptFileId, x.Claim.OverLimit, x.Claim.Justification, x.Claim.Status, x.Claim.SubmittedAt, x.Claim.SubmissionCount,
        x.Claim.DecidedByName, x.Claim.DecidedAt, x.Claim.RejectionReason, x.Claim.FxRate, x.Claim.Reimbursement,
        // Same person, day, category and amount as another live claim: probably the same receipt entered twice.
        db.Set<ExpenseClaim>().Any(o => o.Id != x.Claim.Id && o.WorkerId == x.Claim.WorkerId && o.ExpenseDate == x.Claim.ExpenseDate && o.Category == x.Claim.Category
            && o.Amount.Amount == x.Claim.Amount.Amount && o.Amount.Currency == x.Claim.Amount.Currency
            && o.Status != ExpenseClaimStatus.Withdrawn && o.Status != ExpenseClaimStatus.Rejected)));

    public static IQueryable<ClaimRow> Rows(IAppDb db, IQueryable<Worker> workers) =>
        from claim in db.Set<ExpenseClaim>()
        join worker in workers on claim.WorkerId equals worker.Id
        select new ClaimRow { Claim = claim, Worker = worker };

    public static string Describe(ExpenseClaim claim) =>
        $"{claim.Category.ToString().ToLowerInvariant()} expense of {claim.Amount} on {claim.ExpenseDate.ToString("d MMM yyyy", CultureInfo.InvariantCulture)}";
}

internal sealed class ClaimRow
{
    public ExpenseClaim Claim { get; init; } = null!;

    public Worker Worker { get; init; } = null!;
}

public sealed class ExpenseQueries(IAppDb db, ICurrentUser currentUser, IFxRates fxRates, TimeProvider clock) : IUseCase
{
    public async Task<MyExpensesDto> MineAsync(PageRequest page, CancellationToken ct)
    {
        var workerId = currentUser.RequireWorkerId();
        var worker = await db.Set<Worker>().FirstOrDefaultAsync(w => w.Id == workerId, ct) ?? throw new NotFoundException("Worker");
        var claims = await ExpenseRules.Project(db, ExpenseRules.Rows(db, db.Set<Worker>().Where(w => w.Id == workerId))
                .OrderByDescending(x => x.Claim.SubmittedAt).ThenBy(x => x.Claim.Id))
            .ToPagedAsync(page, ct);
        var reason = ExpenseRules.IneligibilityReason(worker);
        return new MyExpensesDto(reason is null, reason, worker.Compensation.Currency, claims, await ExpenseRules.LimitsAsync(db, worker.OrganizationId, ct));
    }

    /// <summary>The approval queue (or history). People managers see their direct reports' claims only.</summary>
    public async Task<PagedResult<ExpenseClaimDto>> ListAsync(ExpenseClaimStatus? status, PageRequest page, CancellationToken ct)
    {
        currentUser.Require(Permissions.ExpensesApprove);
        var rows = ExpenseRules.Rows(db, ManagerScope.VisibleWorkers(db, currentUser));
        if (status is { } wanted)
        {
            rows = rows.Where(x => x.Claim.Status == wanted);
        }

        rows = status == ExpenseClaimStatus.Submitted
            ? rows.OrderBy(x => x.Claim.SubmittedAt).ThenBy(x => x.Claim.Id) // oldest waiting first
            : rows.OrderByDescending(x => x.Claim.SubmittedAt).ThenBy(x => x.Claim.Id);
        return await ExpenseRules.Project(db, rows).ToPagedAsync(page, ct);
    }

    public async Task<ExpenseClaimDetailDto> GetAsync(Guid claimId, CancellationToken ct)
    {
        if (!currentUser.IsAuthenticated)
        {
            throw new ForbiddenException("Sign in to see this claim.");
        }

        var claim = await ExpenseRules.Project(db, ExpenseRules.Rows(db, db.Set<Worker>()).Where(x => x.Claim.Id == claimId)).FirstOrDefaultAsync(ct)
            ?? throw new NotFoundException("Expense claim");
        var worker = await db.Set<Worker>().FirstAsync(w => w.Id == claim.WorkerId, ct);
        var isOwner = currentUser.WorkerId == claim.WorkerId;
        var canApprove = currentUser.Can(Permissions.ExpensesApprove) && ManagerScope.Covers(currentUser, worker);
        if (!isOwner && !canApprove)
        {
            throw new NotFoundException("Expense claim");
        }

        var duplicates = !claim.PossibleDuplicate ? [] : await ExpenseRules.Project(db, ExpenseRules.Rows(db, db.Set<Worker>())
                .Where(x => x.Claim.Id != claim.Id && x.Claim.WorkerId == claim.WorkerId && x.Claim.ExpenseDate == claim.ExpenseDate && x.Claim.Category == claim.Category
                    && x.Claim.Amount.Amount == claim.Amount.Amount && x.Claim.Amount.Currency == claim.Amount.Currency
                    && x.Claim.Status != ExpenseClaimStatus.Withdrawn && x.Claim.Status != ExpenseClaimStatus.Rejected)
                .OrderBy(x => x.Claim.SubmittedAt).ThenBy(x => x.Claim.Id))
            .Take(10).ToListAsync(ct);
        var limit = (await ExpenseRules.LimitsAsync(db, worker.OrganizationId, ct)).FirstOrDefault(l => l.Category == claim.Category && l.Amount is not null);
        var receiptName = claim.ReceiptFileId is { } fileId
            ? await db.Set<StoredFile>().Where(f => f.Id == fileId).Select(f => f.FileName).FirstOrDefaultAsync(ct)
            : null;
        var payCurrency = worker.Compensation.Currency;
        // The suggested rate is the one payroll would use (organization rate or shared reference), so approver and payroll agree.
        var suggested = await fxRates.GetAsync(claim.Amount.Currency, payCurrency, DateOnly.FromDateTime(clock.GetUtcNow().UtcDateTime), ct);
        return new ExpenseClaimDetailDto(claim, payCurrency, suggested.Rate, duplicates, limit, receiptName,
            canApprove && !isOwner && claim.Status == ExpenseClaimStatus.Submitted, isOwner);
    }
}

public sealed record SubmitExpenseClaimCommand(ExpenseCategory Category, DateOnly? ExpenseDate, decimal? Amount, string? Currency, string? Description, string? Justification = null);

/// <summary>Submits a new claim, or — when <c>claimId</c> is given — corrects and resubmits a rejected one.</summary>
public sealed class SubmitExpenseClaim(IAppDb db, ICurrentUser currentUser, IFileStorage storage, IAuditLog audit, INotifier notifier, TimeProvider clock) : IUseCase
{
    public Task<Guid> Handle(SubmitExpenseClaimCommand command, ReceiptUpload? receipt, CancellationToken ct) => SaveAsync(null, command, receipt, ct);

    public Task<Guid> ResubmitAsync(Guid claimId, SubmitExpenseClaimCommand command, ReceiptUpload? receipt, CancellationToken ct) => SaveAsync(claimId, command, receipt, ct);

    private async Task<Guid> SaveAsync(Guid? claimId, SubmitExpenseClaimCommand command, ReceiptUpload? receipt, CancellationToken ct)
    {
        var workerId = currentUser.RequireWorkerId();
        var worker = await db.Set<Worker>().FirstOrDefaultAsync(w => w.Id == workerId, ct) ?? throw new NotFoundException("Worker");
        ExpenseClaim? existing = null;
        if (claimId is { } id)
        {
            // Someone else's claim id behaves exactly like an unknown id.
            existing = await db.Set<ExpenseClaim>().FirstOrDefaultAsync(c => c.Id == id && c.WorkerId == workerId, ct) ?? throw new NotFoundException("Expense claim");
        }

        if (ExpenseRules.IneligibilityReason(worker) is { } reason)
        {
            throw new ConflictException(reason);
        }

        var today = clock.Today();
        var currencyKnown = Currencies.IsKnown(command.Currency);
        var validator = new Validator()
            .Must(Enum.IsDefined(command.Category), "category", "Choose a category.")
            .Must(command.ExpenseDate is not null, "expenseDate", "Enter the date on the receipt.")
            .Must(command.ExpenseDate is not { } date || date <= today, "expenseDate", "The expense date cannot be in the future.")
            .Must(command.ExpenseDate is not { } old || old >= today.AddDays(-ExpenseClaim.MaxAgeDays), "expenseDate", $"Expenses must be claimed within {ExpenseClaim.MaxAgeDays} days.")
            .Must(command.Amount is > 0m, "amount", "Enter the amount on the receipt.")
            .Must(currencyKnown, "currency", "Choose a currency.")
            .Required(command.Description, "description", "Description", 300)
            .MaxLength(command.Justification, "justification", "Justification", 500)
            .Must(receipt is null || ExpenseRules.ReceiptTypes.Contains(receipt.ContentType), "receipt", "Receipts must be a PDF, PNG or JPEG file.");
        decimal? limit = null;
        if (currencyKnown && command.Amount is { } amount and > 0m)
        {
            var money = new Money(amount, command.Currency!);
            validator.Must(money == money.Rounded(), "amount", $"{money.Currency} amounts have {Currencies.DecimalPlaces(money.Currency)} decimal places.");
            limit = ExpenseRules.LimitIn(money.Currency, await ExpenseRules.LimitsAsync(db, worker.OrganizationId, ct), command.Category);
            validator.Must(limit is null || amount <= limit || !string.IsNullOrWhiteSpace(command.Justification), "justification",
                $"This is above the {command.Category.ToString().ToLowerInvariant()} limit (about {new Money(limit ?? 0m, money.Currency).Rounded()} per claim). Explain why it was necessary.");
        }

        validator.ThrowIfInvalid();

        // Only after everything else is valid do we touch the disk; the StoredFile row joins this unit of work.
        Guid? receiptFileId = null;
        if (receipt is not null)
        {
            var file = await storage.SaveAsync(receipt.Content, receipt.FileName, receipt.ContentType, ExpenseRules.ReceiptPurpose, worker.Id, Permissions.ExpensesApprove, ct);
            receiptFileId = file.Id;
        }

        var value = new Money(command.Amount!.Value, command.Currency!);
        var now = clock.GetUtcNow();
        ExpenseClaim claim;
        if (existing is null)
        {
            claim = ExpenseClaim.Submit(worker.OrganizationId, worker.Id, command.Category, command.ExpenseDate!.Value, value, command.Description!, receiptFileId, limit, command.Justification, today, now);
            db.Set<ExpenseClaim>().Add(claim);
        }
        else
        {
            claim = existing;
            claim.Resubmit(command.Category, command.ExpenseDate!.Value, value, command.Description!, receiptFileId, limit, command.Justification, today, now);
        }

        audit.Record(existing is null ? "expense_claim.submitted" : "expense_claim.resubmitted", nameof(ExpenseClaim), claim.Id, $"{worker.FullName}: {ExpenseRules.Describe(claim)}");
        var text = $"{worker.FullName} claimed {claim.Amount} ({claim.Category.ToString().ToLowerInvariant()}).";
        var link = $"/expenses/{claim.Id}";
        if (worker.ManagerWorkerId is { } managerId)
        {
            await notifier.NotifyWorkerAsync(managerId, "Expense claim to review", text, link, ct);
        }

        // Reimbursement runs through payroll, so the people who can see payroll (finance, HR, admins) are the back-stop
        // approvers. "expenses.approve" would also notify every people manager, including those of other teams.
        await notifier.NotifyPermissionAsync(Permissions.PayrollRead, "Expense claim to review", text, link, ct);
        await db.SaveChangesAsync(ct);
        return claim.Id;
    }
}

public sealed class WithdrawExpenseClaim(IAppDb db, ICurrentUser currentUser, IAuditLog audit) : IUseCase
{
    public async Task Handle(Guid claimId, CancellationToken ct)
    {
        var workerId = currentUser.RequireWorkerId();
        var claim = await db.Set<ExpenseClaim>().FirstOrDefaultAsync(c => c.Id == claimId && c.WorkerId == workerId, ct) ?? throw new NotFoundException("Expense claim");
        claim.Withdraw();
        audit.Record("expense_claim.withdrawn", nameof(ExpenseClaim), claim.Id, $"Withdrew {ExpenseRules.Describe(claim)}");
        await db.SaveChangesAsync(ct);
    }
}

/// <param name="FxRate">Units of the worker's pay currency per one unit of the claim currency. Ignored (it is 1) when the two match.</param>
public sealed record ApproveExpenseClaimCommand(Guid ClaimId, decimal? FxRate = null);

public sealed record RejectExpenseClaimCommand(Guid ClaimId, string Reason);

public sealed class DecideExpenseClaim(IAppDb db, ICurrentUser currentUser, IAuditLog audit, INotifier notifier, TimeProvider clock, IFxRates fxRates) : IUseCase
{
    /// <summary>How far a confirmed rate may sit from the indicative one before we assume a typo or an inverted rate.</summary>
    public const decimal RateTolerance = 0.5m;

    public async Task ApproveAsync(ApproveExpenseClaimCommand command, CancellationToken ct)
    {
        var (claim, worker) = await LoadDecidableAsync(command.ClaimId, ct);
        var payCurrency = worker.Compensation.Currency;
        var rate = 1m;
        if (payCurrency != claim.Amount.Currency)
        {
            var indicative = (await fxRates.GetAsync(claim.Amount.Currency, payCurrency, clock.Today(), ct)).Rate;
            var validator = new Validator().Must(command.FxRate is > 0m, "fxRate", $"Enter the exchange rate: how many {payCurrency} for 1 {claim.Amount.Currency}.");
            if (command.FxRate is { } given and > 0m)
            {
                validator
                    .Must(Math.Abs(given - indicative) <= indicative * RateTolerance, "fxRate",
                        $"That is far from the indicative rate of {indicative.ToString("0.########", CultureInfo.InvariantCulture)} {payCurrency} per {claim.Amount.Currency}. Check the direction of the rate.")
                    .Must(decimal.Round(given, 8) == given, "fxRate", "Use at most 8 decimal places.");
            }

            validator.ThrowIfInvalid();
            rate = command.FxRate!.Value;
        }

        claim.Approve(currentUser.UserId, currentUser.DisplayName, payCurrency, rate, clock.Today(), clock.GetUtcNow());
        audit.Record("expense_claim.approved", nameof(ExpenseClaim), claim.Id, $"Approved {worker.FullName}'s {ExpenseRules.Describe(claim)}; reimbursing {claim.Reimbursement}",
            new { amount = claim.Amount.Amount, currency = claim.Amount.Currency, fxRate = rate, reimbursement = claim.Reimbursement.Amount, reimbursementCurrency = claim.Reimbursement.Currency });
        await notifier.NotifyWorkerAsync(claim.WorkerId, "Expense approved", $"Your {ExpenseRules.Describe(claim)} was approved. {claim.Reimbursement} will be added to your next pay.", "/me/expenses", ct);
        await db.SaveChangesAsync(ct);
    }

    public async Task RejectAsync(RejectExpenseClaimCommand command, CancellationToken ct)
    {
        var (claim, worker) = await LoadDecidableAsync(command.ClaimId, ct);
        new Validator().Required(command.Reason, "reason", "Reason", 500).ThrowIfInvalid();
        claim.Reject(currentUser.UserId, currentUser.DisplayName, command.Reason, clock.GetUtcNow());
        audit.Record("expense_claim.rejected", nameof(ExpenseClaim), claim.Id, $"Rejected {worker.FullName}'s {ExpenseRules.Describe(claim)}", new { reason = claim.RejectionReason });
        await notifier.NotifyWorkerAsync(claim.WorkerId, "Expense not approved", $"Your {ExpenseRules.Describe(claim)} was not approved: {claim.RejectionReason} You can correct it and send it again.", "/me/expenses", ct);
        await db.SaveChangesAsync(ct);
    }

    private async Task<(ExpenseClaim Claim, Worker Worker)> LoadDecidableAsync(Guid claimId, CancellationToken ct)
    {
        currentUser.Require(Permissions.ExpensesApprove);
        var claim = await db.Set<ExpenseClaim>().FirstOrDefaultAsync(c => c.Id == claimId, ct) ?? throw new NotFoundException("Expense claim");
        var worker = await db.Set<Worker>().FirstAsync(w => w.Id == claim.WorkerId, ct);
        if (currentUser.WorkerId == claim.WorkerId)
        {
            // Checked before the scope rule so the person gets an explanation rather than "not found" for their own claim.
            throw new ForbiddenException("You cannot decide your own expense claim.");
        }

        if (!ManagerScope.Covers(currentUser, worker))
        {
            throw new NotFoundException("Expense claim");
        }

        return (claim, worker);
    }
}

public sealed record SaveExpenseLimitCommand(ExpenseCategory Category, decimal? Amount);

/// <summary>Per-claim limits by category, in the organization's billing currency. Setting no amount removes the limit.</summary>
public sealed class ManageExpenseLimits(IAppDb db, ICurrentUser currentUser, IAuditLog audit) : IUseCase
{
    public async Task<IReadOnlyList<ExpenseLimitDto>> ListAsync(CancellationToken ct)
    {
        currentUser.Require(Permissions.ExpensesApprove);
        return await ExpenseRules.LimitsAsync(db, currentUser.OrganizationId, ct);
    }

    public async Task SaveAsync(SaveExpenseLimitCommand command, CancellationToken ct)
    {
        currentUser.Require(Permissions.ExpensesApprove);
        if (currentUser.Role == OrgRole.PeopleManager)
        {
            // A people manager approves for their team but does not set company policy.
            throw new ForbiddenException("Expense limits are set by finance, HR or an admin.");
        }

        var billingCurrency = await db.Set<Organization>().Where(o => o.Id == currentUser.OrganizationId).Select(o => o.BillingCurrency).FirstAsync(ct);
        var amount = command.Amount is > 0m ? new Money(command.Amount.Value, billingCurrency) : (Money?)null;
        new Validator()
            .Must(Enum.IsDefined(command.Category), "category", "Choose a category.")
            .Must(command.Amount is null or >= 0m, "amount", "Enter a positive amount, or leave it empty for no limit.")
            .Must(amount is not { } money || money == money.Rounded(), "amount", $"{billingCurrency} amounts have {Currencies.DecimalPlaces(billingCurrency)} decimal places.")
            .ThrowIfInvalid();

        var limit = await db.Set<ExpenseLimit>().FirstOrDefaultAsync(l => l.Category == command.Category, ct);
        if (amount is not { } value)
        {
            if (limit is not null)
            {
                db.Set<ExpenseLimit>().Remove(limit);
                audit.Record("expense_limit.removed", nameof(ExpenseLimit), limit.Id, $"Removed the {command.Category.ToString().ToLowerInvariant()} expense limit");
            }
        }
        else
        {
            if (limit is null)
            {
                limit = ExpenseLimit.Create(currentUser.OrganizationId, command.Category, value);
                db.Set<ExpenseLimit>().Add(limit);
            }
            else
            {
                limit.Change(value);
            }

            audit.Record("expense_limit.saved", nameof(ExpenseLimit), limit.Id, $"Set the {command.Category.ToString().ToLowerInvariant()} expense limit to {value} per claim");
        }

        await db.SaveChangesAsync(ct);
    }
}

/// <summary>
/// Payroll seam: approved claims become <see cref="PayrollInputKind.Reimbursement"/> inputs in the worker's pay currency
/// (converted at approval, at the stored rate). A claim is "in the period" once it was approved on or before the period end.
/// </summary>
public sealed class ExpenseReimbursementPayrollInputs(IAppDb db, INotifier notifier, TimeProvider clock) : IPayrollInputProvider
{
    public const string SourceType = "expense_claim";
    public const string Code = "EXPENSE";

    public async Task<IReadOnlyList<PayrollInput>> GetInputsAsync(IReadOnlyCollection<Guid> workerIds, DateOnly periodStart, DateOnly periodEnd, CancellationToken ct)
    {
        if (workerIds.Count == 0)
        {
            return [];
        }

        var claims = await db.Set<ExpenseClaim>()
            .Where(c => workerIds.Contains(c.WorkerId) && c.Status == ExpenseClaimStatus.Approved && c.PayrollRunId == null && c.ApprovedOn != null && c.ApprovedOn <= periodEnd)
            .OrderBy(c => c.ApprovedOn).ThenBy(c => c.Id)
            .ToListAsync(ct);
        return claims.Select(c => new PayrollInput(
            c.WorkerId, PayrollInputKind.Reimbursement, Code,
            $"Expense: {c.Category} {c.ExpenseDate.ToString("d MMM yyyy", CultureInfo.InvariantCulture)} – {(c.Description.Length > 80 ? c.Description[..80] + "…" : c.Description)}",
            c.Reimbursement, 1m, SourceType, c.Id)).ToList();
    }

    public async Task MarkIncludedAsync(IReadOnlyCollection<PayrollInput> inputs, Guid payrollRunId, CancellationToken ct)
    {
        var ids = inputs.Where(i => i.SourceType == SourceType).Select(i => i.SourceId).Distinct().ToList();
        if (ids.Count == 0)
        {
            return;
        }

        var claims = await db.Set<ExpenseClaim>().Where(c => ids.Contains(c.Id)).ToListAsync(ct);
        if (claims.Count != ids.Count)
        {
            throw new InvalidOperationException("Payroll tried to mark expense claims that do not exist in this organization.");
        }

        var now = clock.GetUtcNow();
        foreach (var claim in claims)
        {
            var alreadyDone = claim.Status == ExpenseClaimStatus.Reimbursed;
            claim.MarkReimbursed(payrollRunId, now); // throws if another run already paid it
            if (!alreadyDone)
            {
                await notifier.NotifyWorkerAsync(claim.WorkerId, "Expense reimbursed", $"{claim.Reimbursement} for your {ExpenseRules.Describe(claim)} is included in your pay.", "/me/expenses", ct);
            }
        }

        // Flushed here, inside payroll's transaction, so "never returned again" does not depend on what the caller does next.
        await db.SaveChangesAsync(ct);
    }
}
