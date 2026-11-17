using Microsoft.EntityFrameworkCore;
using Waypoint.Application.Abstractions;
using Waypoint.Application.Common;
using Waypoint.Domain.Common;
using Waypoint.Domain.Countries;
using Waypoint.Domain.Identity;
using Waypoint.Domain.People;
using Waypoint.Domain.Workforce;

namespace Waypoint.Application.People;

/// <summary>
/// Field rules shared by the wizard steps, the final "create hire" and the API. A step validates only its own
/// fields; completion runs ALL of these again, because a draft saved last week may no longer be valid today.
/// </summary>
internal static class HireRules
{
    public static async Task ValidatePersonAsync(IAppDb db, Validator validator, string? firstName, string? lastName, string? email, string? jobTitle, string? department, Guid? managerWorkerId, Guid? selfWorkerId, CancellationToken ct)
    {
        validator
            .Required(firstName, "firstName", "First name", 80)
            .Required(lastName, "lastName", "Last name", 80)
            .Email(email, "email")
            .Required(jobTitle, "jobTitle", "Job title", 120)
            .MaxLength(department, "department", "Department", 120);

        var normalized = User.NormalizeEmail(email);
        if (normalized.Length > 0 && await db.Set<Worker>().AnyAsync(w => w.Email == normalized && w.Id != selfWorkerId, ct))
        {
            validator.Add("email", "Another worker in this organization already uses this email address.");
        }

        if (managerWorkerId is { } managerId)
        {
            validator.Must(managerId != selfWorkerId, "managerWorkerId", "A worker cannot be their own manager.");
            if (!await db.Set<Worker>().AnyAsync(w => w.Id == managerId && w.Status != WorkerStatus.Ended, ct))
            {
                validator.Add("managerWorkerId", "Choose a manager from the list.");
            }
        }
    }

    public static void ValidateBasics(Validator validator, WorkerType? type, string? countryCode)
    {
        validator.Must(type is not null, "type", "Choose how this person will be engaged.");
        var code = countryCode?.Trim().ToUpperInvariant() ?? "";
        if (type == WorkerType.Contractor)
        {
            validator.Must(code.Length == 2 && code.All(char.IsAsciiLetterUpper), "countryCode", "Choose the country the contractor works from.");
        }
        else
        {
            validator.Must(CountryCatalog.Find(code) is { EorSupported: true }, "countryCode", "Choose a country where Employer of Record is available.");
        }
    }

    public static void ValidateCompensation(Validator validator, WorkerType type, string countryCode, decimal? amount, string? currency, PayBasis? payBasis, DateOnly? startDate, DateOnly today)
    {
        validator.Must(amount is > 0m and <= EmploymentCostCalculator.MaxAnnualGross, "compensationAmount", "Enter an amount greater than zero.");
        if (type == WorkerType.EorEmployee)
        {
            var local = CountryCatalog.Find(countryCode)?.Currency;
            validator
                .Must(payBasis == PayBasis.Annual, "payBasis", "Employees are paid an annual salary.")
                .Must(local is not null && string.Equals(currency?.Trim(), local, StringComparison.OrdinalIgnoreCase), "compensationCurrency", $"Employees in {countryCode} are paid in {local}.");
        }
        else
        {
            validator
                .Must(payBasis is PayBasis.Monthly or PayBasis.Hourly, "payBasis", "Contractors are paid a monthly or an hourly rate.")
                .Must(Currencies.IsKnown(currency), "compensationCurrency", "Choose the currency the contractor invoices in.");
        }

        if (startDate is not { } start)
        {
            validator.Add("startDate", "Start date is required.");
        }
        else
        {
            validator
                .Must(start >= today, "startDate", "The start date cannot be in the past.")
                .Must(start <= today.AddYears(2), "startDate", "The start date must be within the next two years.");
        }
    }

    public static void ValidateTerms(Validator validator, WorkerType type, string countryCode, ContractTerms terms)
    {
        foreach (var problem in ContractTermsPolicy.Validate(type, CountryCatalog.Find(countryCode), terms))
        {
            validator.Add(problem.Field, problem.Message);
        }
    }
}

public sealed record HireWorkerCommand(
    WorkerType? Type, string? CountryCode, string? FirstName, string? LastName, string? Email, string? JobTitle, string? Department, Guid? ManagerWorkerId,
    decimal? CompensationAmount, string? CompensationCurrency, PayBasis? PayBasis, DateOnly? StartDate,
    int? ProbationDays, int? NoticePeriodDays, int? PaidLeaveDays, string? ScopeOfWork);

public sealed record HireCreated(Guid WorkerId, Guid ContractId);

/// <summary>
/// The single code path that turns hire data into records: a <see cref="Worker"/> in Draft, a draft agreement with
/// its first rendered version, and the opening row of the compensation history. The wizard and the API both end here.
/// Adds to the unit of work; the calling use case saves.
/// </summary>
public sealed class HiringService(IAppDb db, ICurrentUser currentUser, IAuditLog audit, ContractIssuer contracts, TimeProvider clock) : IScoped
{
    public async Task<(Worker Worker, Contract Contract)> CreateAsync(HireWorkerCommand command, CancellationToken ct)
    {
        var today = PeopleAccess.Today(clock);
        var validator = new Validator();
        HireRules.ValidateBasics(validator, command.Type, command.CountryCode);
        await HireRules.ValidatePersonAsync(db, validator, command.FirstName, command.LastName, command.Email, command.JobTitle, command.Department, command.ManagerWorkerId, null, ct);
        var type = command.Type ?? WorkerType.EorEmployee;
        var countryCode = command.CountryCode?.Trim().ToUpperInvariant() ?? "";
        var defaults = ContractTermsPolicy.Defaults(type, CountryCatalog.Find(countryCode));
        var terms = new ContractTerms(
            command.ProbationDays ?? defaults.ProbationDays,
            command.NoticePeriodDays ?? defaults.NoticePeriodDays,
            command.PaidLeaveDays ?? defaults.PaidLeaveDays,
            command.ScopeOfWork);
        if (command.Type is not null)
        {
            var currency = command.CompensationCurrency ?? (type == WorkerType.EorEmployee ? CountryCatalog.Find(countryCode)?.Currency : null);
            HireRules.ValidateCompensation(validator, type, countryCode, command.CompensationAmount, currency, command.PayBasis ?? (type == WorkerType.EorEmployee ? PayBasis.Annual : null), command.StartDate, today);
            HireRules.ValidateTerms(validator, type, countryCode, terms);
        }

        validator.ThrowIfInvalid();

        var payCurrency = command.CompensationCurrency ?? CountryCatalog.Get(countryCode).Currency;
        var payBasis = command.PayBasis ?? PayBasis.Annual;
        var worker = Worker.Create(
            currentUser.OrganizationId, type, command.FirstName!, command.LastName!, command.Email!, countryCode, command.JobTitle!,
            new Money(command.CompensationAmount!.Value, payCurrency), payBasis, command.StartDate, command.Department, command.ManagerWorkerId);
        db.Set<Worker>().Add(worker);

        var contract = Contract.Draft(worker.OrganizationId, worker.Id, type == WorkerType.EorEmployee ? ContractKind.Employment : ContractKind.Contractor, terms);
        db.Set<Contract>().Add(contract);
        await contracts.IssueVersionAsync(contract, worker, "Initial agreement", null, ct);

        db.Set<CompensationChange>().Add(CompensationChange.Initial(worker, command.StartDate!.Value, currentUser.UserId, currentUser.DisplayName, clock.GetUtcNow()));
        audit.Record("worker.hired", nameof(Worker), worker.Id, $"Created {worker.FullName} as {(type == WorkerType.EorEmployee ? "an EOR employee" : "a contractor")} in {countryCode}", new { type, countryCode, worker.JobTitle });
        return (worker, contract);
    }
}

/// <summary>Creates a hire in one call (the API's <c>POST /workers</c>). The guided flow uses <see cref="CompleteHire"/> instead.</summary>
public sealed class HireWorker(IAppDb db, ICurrentUser currentUser, HiringService hiring) : IUseCase
{
    public async Task<HireCreated> Handle(HireWorkerCommand command, CancellationToken ct)
    {
        currentUser.Require(Permissions.WorkersManage);
        var (worker, contract) = await hiring.CreateAsync(command, ct);
        await db.SaveChangesAsync(ct);
        return new HireCreated(worker.Id, contract.Id);
    }
}

public sealed record HireDraftDto(
    Guid Id, HireDraftStatus Status, int ReachedStep, WorkerType? Type, string? CountryCode,
    string? FirstName, string? LastName, string? Email, string? JobTitle, string? Department, Guid? ManagerWorkerId, string? ManagerName,
    decimal? CompensationAmount, string? CompensationCurrency, PayBasis? PayBasis, DateOnly? StartDate,
    int? ProbationDays, int? NoticePeriodDays, int? PaidLeaveDays, string? ScopeOfWork,
    Guid? QuoteId, Guid? WorkerId, string CreatedByName, DateTimeOffset UpdatedAt, CostEstimate? Estimate)
{
    public string DisplayName => string.IsNullOrWhiteSpace(FirstName) && string.IsNullOrWhiteSpace(LastName) ? "Unnamed hire" : $"{FirstName} {LastName}".Trim();
}

public sealed class StartHireDraft(IAppDb db, ICurrentUser currentUser) : IUseCase
{
    /// <param name="quoteId">Start from a saved quote (country and salary pre-filled), or null for an empty draft.</param>
    public async Task<Guid> Handle(Guid? quoteId, CancellationToken ct)
    {
        currentUser.Require(Permissions.WorkersManage);
        var draft = HireDraft.Start(currentUser.OrganizationId, currentUser.RequireUserId(), currentUser.DisplayName);
        if (quoteId is { } id)
        {
            var quote = await db.Set<Quote>().FirstOrDefaultAsync(q => q.Id == id, ct) ?? throw new NotFoundException("Quote");
            draft.PrefillFromQuote(quote);
        }

        db.Set<HireDraft>().Add(draft);
        await db.SaveChangesAsync(ct);
        return draft.Id;
    }
}

public sealed class ListHireDrafts(IAppDb db, ICurrentUser currentUser) : IUseCase
{
    public async Task<PagedResult<HireDraftDto>> Handle(PageRequest page, CancellationToken ct)
    {
        currentUser.Require(Permissions.WorkersManage);
        var drafts = await db.Set<HireDraft>().AsNoTracking()
            .Where(d => d.Status == HireDraftStatus.InProgress)
            .OrderByDescending(d => d.UpdatedAt).ThenBy(d => d.Id)
            .ToPagedAsync(page, ct);
        return new PagedResult<HireDraftDto>(drafts.Items.Select(d => HireDraftReader.Map(d, null, null)).ToList(), drafts.Page, drafts.PageSize, drafts.TotalCount);
    }
}

internal static class HireDraftReader
{
    public static HireDraftDto Map(HireDraft d, string? managerName, CostEstimate? estimate) => new(
        d.Id, d.Status, d.ReachedStep, d.Type, d.CountryCode, d.FirstName, d.LastName, d.Email, d.JobTitle, d.Department, d.ManagerWorkerId, managerName,
        d.CompensationAmount, d.CompensationCurrency, d.PayBasis, d.StartDate, d.ProbationDays, d.NoticePeriodDays, d.PaidLeaveDays, d.ScopeOfWork,
        d.QuoteId, d.WorkerId, d.CreatedByName, d.UpdatedAt, estimate);

    public static async Task<HireDraft> LoadAsync(IAppDb db, Guid draftId, CancellationToken ct) =>
        await db.Set<HireDraft>().FirstOrDefaultAsync(d => d.Id == draftId, ct) ?? throw new NotFoundException("Hire draft");
}

public sealed class GetHireDraft(IAppDb db, ICurrentUser currentUser, IFxRates fxRates, TimeProvider clock) : IUseCase
{
    public async Task<HireDraftDto> Handle(Guid draftId, CancellationToken ct)
    {
        currentUser.Require(Permissions.WorkersManage);
        var draft = await db.Set<HireDraft>().AsNoTracking().FirstOrDefaultAsync(d => d.Id == draftId, ct) ?? throw new NotFoundException("Hire draft");
        var managerName = draft.ManagerWorkerId is { } managerId
            ? await db.Set<Worker>().Where(w => w.Id == managerId).Select(w => w.FirstName + " " + w.LastName).FirstOrDefaultAsync(ct)
            : null;

        CostEstimate? estimate = null;
        if (draft is { Type: WorkerType.EorEmployee, CompensationAmount: > 0m } && CountryCatalog.Find(draft.CountryCode) is { } country)
        {
            var organizationId = currentUser.OrganizationId;
            var billing = await db.Set<Organization>().Where(o => o.Id == organizationId).Select(o => o.BillingCurrency).FirstAsync(ct);
            var rate = await fxRates.GetAsync(country.Currency, billing, DateOnly.FromDateTime(clock.GetUtcNow().UtcDateTime), ct);
            estimate = EmploymentCostCalculator.Calculate(country, draft.CompensationAmount.Value, billing, rate.Rate, FeeSchedule.MonthlyFee(WorkerType.EorEmployee, billing));
        }

        return HireDraftReader.Map(draft, managerName, estimate);
    }
}

public sealed record HireBasicsCommand(Guid DraftId, WorkerType? Type, string? CountryCode);

public sealed record HirePersonCommand(Guid DraftId, string? FirstName, string? LastName, string? Email, string? JobTitle, string? Department, Guid? ManagerWorkerId);

public sealed record HireCompensationCommand(Guid DraftId, decimal? CompensationAmount, string? CompensationCurrency, PayBasis? PayBasis, DateOnly? StartDate);

public sealed record HireTermsCommand(Guid DraftId, int? ProbationDays, int? NoticePeriodDays, int? PaidLeaveDays, string? ScopeOfWork);

/// <summary>
/// Saves one step of the guided hire flow. One class with a method per step (rather than four classes) because the
/// steps share everything except their fields: same permission, same draft, same "must still be in progress" rule.
/// </summary>
public sealed class EditHireDraft(IAppDb db, ICurrentUser currentUser, TimeProvider clock) : IUseCase
{
    public async Task BasicsAsync(HireBasicsCommand command, CancellationToken ct)
    {
        var draft = await BeginAsync(command.DraftId, ct);
        var validator = new Validator();
        HireRules.ValidateBasics(validator, command.Type, command.CountryCode);
        validator.ThrowIfInvalid();
        draft.SetBasics(command.Type!.Value, command.CountryCode!);
        await db.SaveChangesAsync(ct);
    }

    public async Task PersonAsync(HirePersonCommand command, CancellationToken ct)
    {
        var draft = await BeginAsync(command.DraftId, ct);
        var validator = new Validator();
        await HireRules.ValidatePersonAsync(db, validator, command.FirstName, command.LastName, command.Email, command.JobTitle, command.Department, command.ManagerWorkerId, null, ct);
        validator.ThrowIfInvalid();
        draft.SetPerson(command.FirstName!, command.LastName!, command.Email!, command.JobTitle!, command.Department, command.ManagerWorkerId);
        await db.SaveChangesAsync(ct);
    }

    public async Task CompensationAsync(HireCompensationCommand command, CancellationToken ct)
    {
        var draft = await BeginAsync(command.DraftId, ct);
        var (type, country) = RequireBasics(draft);
        var currency = type == WorkerType.EorEmployee ? CountryCatalog.Get(country).Currency : command.CompensationCurrency;
        var basis = type == WorkerType.EorEmployee ? PayBasis.Annual : command.PayBasis;
        var validator = new Validator();
        HireRules.ValidateCompensation(validator, type, country, command.CompensationAmount, currency, basis, command.StartDate, PeopleAccess.Today(clock));
        validator.ThrowIfInvalid();
        draft.SetCompensation(command.CompensationAmount!.Value, currency!, basis!.Value, command.StartDate!.Value);
        await db.SaveChangesAsync(ct);
    }

    public async Task TermsAsync(HireTermsCommand command, CancellationToken ct)
    {
        var draft = await BeginAsync(command.DraftId, ct);
        var (type, country) = RequireBasics(draft);
        var validator = new Validator()
            .Must(command.NoticePeriodDays is not null, "noticePeriodDays", "Notice period is required.");
        if (type == WorkerType.EorEmployee)
        {
            validator
                .Must(command.ProbationDays is not null, "probationDays", "Probation is required (enter 0 for none).")
                .Must(command.PaidLeaveDays is not null, "paidLeaveDays", "Paid leave is required.");
        }

        validator.ThrowIfInvalid();
        var terms = new ContractTerms(command.ProbationDays ?? 0, command.NoticePeriodDays!.Value, command.PaidLeaveDays ?? 0, command.ScopeOfWork);
        HireRules.ValidateTerms(validator, type, country, terms);
        validator.ThrowIfInvalid();
        draft.SetTerms(terms);
        await db.SaveChangesAsync(ct);
    }

    public async Task DiscardAsync(Guid draftId, CancellationToken ct)
    {
        var draft = await BeginAsync(draftId, ct);
        draft.Discard();
        await db.SaveChangesAsync(ct);
    }

    private async Task<HireDraft> BeginAsync(Guid draftId, CancellationToken ct)
    {
        currentUser.Require(Permissions.WorkersManage);
        var draft = await HireDraftReader.LoadAsync(db, draftId, ct);
        if (draft.Status != HireDraftStatus.InProgress)
        {
            throw new ConflictException($"This hire draft is already {draft.Status.ToString().ToLowerInvariant()}.");
        }

        return draft;
    }

    private static (WorkerType Type, string Country) RequireBasics(HireDraft draft) =>
        draft is { Type: { } type, CountryCode: { } country }
            ? (type, country)
            : throw new ConflictException("Choose the engagement type and country first.");
}

/// <summary>
/// Turns a finished draft into a worker and a draft agreement. Safe to retry: the draft's status is checked and
/// changed in the same transaction as the inserts, and the draft row's concurrency token (xmin) makes the second of
/// two simultaneous submissions fail instead of creating a second worker.
/// </summary>
public sealed class CompleteHire(IAppDb db, ICurrentUser currentUser, HiringService hiring) : IUseCase
{
    public async Task<HireCreated> Handle(Guid draftId, CancellationToken ct)
    {
        currentUser.Require(Permissions.WorkersManage);
        var draft = await HireDraftReader.LoadAsync(db, draftId, ct);
        if (draft.Status == HireDraftStatus.Completed)
        {
            throw new ConflictException("This hire was already created from the draft.");
        }

        if (draft.Status != HireDraftStatus.InProgress || draft.ReachedStep < HireDraft.LastStep)
        {
            throw new ConflictException("Finish every step of the hire before creating it.");
        }

        var (worker, contract) = await hiring.CreateAsync(
            new HireWorkerCommand(
                draft.Type, draft.CountryCode, draft.FirstName, draft.LastName, draft.Email, draft.JobTitle, draft.Department, draft.ManagerWorkerId,
                draft.CompensationAmount, draft.CompensationCurrency, draft.PayBasis, draft.StartDate,
                draft.ProbationDays, draft.NoticePeriodDays, draft.PaidLeaveDays, draft.ScopeOfWork),
            ct);
        draft.MarkCompleted(worker.Id);
        if (draft.QuoteId is { } quoteId && await db.Set<Quote>().FirstOrDefaultAsync(q => q.Id == quoteId, ct) is { } quote)
        {
            quote.MarkConverted(worker.Id);
        }

        await db.SaveChangesAsync(ct);
        return new HireCreated(worker.Id, contract.Id);
    }
}
