using Microsoft.EntityFrameworkCore;
using Waypoint.Application.Abstractions;
using Waypoint.Application.Common;
using Waypoint.Domain.Common;
using Waypoint.Domain.Identity;
using Waypoint.Domain.People;
using Waypoint.Domain.Platform;
using Waypoint.Domain.Workforce;

namespace Waypoint.Application.People;

/// <summary>
/// The one place that answers "which workers may this caller see?". Every People query starts here, so the
/// people-manager rule (direct reports only) cannot be forgotten in one use case and remembered in another.
/// </summary>
internal static class PeopleAccess
{
    public static IQueryable<Worker> VisibleWorkers(IAppDb db, ICurrentUser user)
    {
        var workers = db.Set<Worker>().AsQueryable();
        if (user.Role != OrgRole.PeopleManager)
        {
            return workers;
        }

        // A people manager without a worker record manages nobody: Guid.Empty matches no ManagerWorkerId.
        var self = user.WorkerId ?? Guid.Empty;
        return workers.Where(w => w.ManagerWorkerId == self);
    }

    /// <summary>Loads a worker the caller may see. Another tenant's id and "not my report" both answer 404.</summary>
    public static async Task<Worker> VisibleWorkerAsync(IAppDb db, ICurrentUser user, Guid workerId, CancellationToken ct) =>
        await VisibleWorkers(db, user).FirstOrDefaultAsync(w => w.Id == workerId, ct) ?? throw new NotFoundException("Worker");

    public static async Task<Worker> WorkerAsync(IAppDb db, Guid workerId, CancellationToken ct) =>
        await db.Set<Worker>().FirstOrDefaultAsync(w => w.Id == workerId, ct) ?? throw new NotFoundException("Worker");

    /// <summary>The business date. UTC on purpose: one definition of "today" for every tenant (see journal chapter 14 for the trade-off).</summary>
    public static DateOnly Today(TimeProvider clock) => DateOnly.FromDateTime(clock.GetUtcNow().UtcDateTime);

    /// <summary>"14 Jan 2027", culture-invariant, for notification and audit text.</summary>
    public static string Show(DateOnly date) => date.ToString("d MMM yyyy", System.Globalization.CultureInfo.InvariantCulture);

    public static void Throw(this IEnumerable<TermsProblem> problems)
    {
        var validator = new Validator();
        foreach (var problem in problems)
        {
            validator.Add(problem.Field, problem.Message);
        }

        validator.ThrowIfInvalid();
    }
}

public sealed record WorkerFilter(string? Search = null, WorkerStatus? Status = null, WorkerType? Type = null, string? CountryCode = null);

public sealed record WorkerListItemDto(
    Guid Id, string FullName, string Email, WorkerType Type, WorkerStatus Status, string CountryCode,
    string JobTitle, string? Department, DateOnly? StartDate, DateOnly? EndDate, Guid? ManagerWorkerId, string? ManagerName);

public sealed class ListWorkers(IAppDb db, ICurrentUser currentUser) : IUseCase
{
    public async Task<PagedResult<WorkerListItemDto>> Handle(WorkerFilter filter, PageRequest page, CancellationToken ct)
    {
        currentUser.Require(Permissions.WorkersRead);
        var workers = PeopleAccess.VisibleWorkers(db, currentUser);

        if (filter.Status is { } status)
        {
            workers = workers.Where(w => w.Status == status);
        }

        if (filter.Type is { } type)
        {
            workers = workers.Where(w => w.Type == type);
        }

        if (!string.IsNullOrWhiteSpace(filter.CountryCode))
        {
            var country = filter.CountryCode.Trim().ToUpperInvariant();
            workers = workers.Where(w => w.CountryCode == country);
        }

        if (!string.IsNullOrWhiteSpace(filter.Search))
        {
            // Contains() is parameterised and escaped by EF, so "%" or "_" typed by a user is matched literally.
            var term = filter.Search.Trim().ToLowerInvariant();
            if (term.Length > 100)
            {
                term = term[..100];
            }

            workers = workers.Where(w =>
                (w.FirstName + " " + w.LastName).ToLower().Contains(term)
                || w.Email.Contains(term)
                || w.JobTitle.ToLower().Contains(term)
                || (w.Department != null && w.Department.ToLower().Contains(term)));
        }

        var query =
            from w in workers
            join m in db.Set<Worker>() on w.ManagerWorkerId equals (Guid?)m.Id into managers
            from m in managers.DefaultIfEmpty()
            orderby w.LastName, w.FirstName, w.Id
            select new WorkerListItemDto(
                w.Id, w.FirstName + " " + w.LastName, w.Email, w.Type, w.Status, w.CountryCode, w.JobTitle, w.Department,
                w.StartDate, w.EndDate, w.ManagerWorkerId, m == null ? null : m.FirstName + " " + m.LastName);
        return await query.ToPagedAsync(page, ct);
    }
}

public sealed record PersonalDetailsDto(string? Phone, DateOnly? DateOfBirth, string? Nationality, string? HomeAddress, string? EmergencyContactName, string? EmergencyContactPhone);

public sealed record BankDetailsDto(string AccountHolderName, string BankName, string BankCountryCode, string Currency, string MaskedAccount, DateTimeOffset UpdatedAt);

public sealed record WorkerRefDto(Guid Id, string FullName, string JobTitle, WorkerStatus Status);

public sealed record ContractSummaryDto(Guid Id, ContractKind Kind, ContractStatus Status, int CurrentVersion, int ActiveVersion, int ProbationDays, int NoticePeriodDays, int PaidLeaveDays);

public sealed record WorkerProfileDto(
    Guid Id, WorkerType Type, WorkerStatus Status, string FirstName, string LastName, string FullName, string Email,
    string CountryCode, string JobTitle, string? Department, Guid? ManagerWorkerId, string? ManagerName,
    DateOnly? StartDate, DateOnly? EndDate, string? EndReason, Money Compensation, PayBasis PayBasis, bool HasLogin,
    PersonalDetailsDto? PersonalDetails, BankDetailsDto? BankDetails, bool BankDetailsOnFile,
    ContractSummaryDto? Contract, IReadOnlyList<WorkerRefDto> DirectReports);

public sealed class GetWorkerProfile(IAppDb db, ICurrentUser currentUser) : IUseCase
{
    public async Task<WorkerProfileDto> Handle(Guid workerId, CancellationToken ct)
    {
        currentUser.Require(Permissions.WorkersRead);
        var worker = await PeopleAccess.VisibleWorkers(db, currentUser).AsNoTracking().FirstOrDefaultAsync(w => w.Id == workerId, ct)
            ?? throw new NotFoundException("Worker");

        var managerName = worker.ManagerWorkerId is { } managerId
            ? await db.Set<Worker>().Where(w => w.Id == managerId).Select(w => w.FirstName + " " + w.LastName).FirstOrDefaultAsync(ct)
            : null;
        var reports = await db.Set<Worker>()
            .Where(w => w.ManagerWorkerId == workerId && w.Status != WorkerStatus.Ended)
            .OrderBy(w => w.LastName).ThenBy(w => w.FirstName).ThenBy(w => w.Id)
            .Take(50)
            .Select(w => new WorkerRefDto(w.Id, w.FirstName + " " + w.LastName, w.JobTitle, w.Status))
            .ToListAsync(ct);
        var contract = await db.Set<Contract>().AsNoTracking().FirstOrDefaultAsync(c => c.WorkerId == workerId, ct);
        var bank = await db.Set<BankDetails>().AsNoTracking().FirstOrDefaultAsync(b => b.WorkerId == workerId, ct);

        // Personal details and bank data are need-to-know: a people manager sees who reports to them, not where they live.
        var canSeePersonal = currentUser.Can(Permissions.WorkersManage);
        var canSeeBank = currentUser.Can(Permissions.WorkersManage) || currentUser.Can(Permissions.PayrollRead);
        return new WorkerProfileDto(
            worker.Id, worker.Type, worker.Status, worker.FirstName, worker.LastName, worker.FullName, worker.Email,
            worker.CountryCode, worker.JobTitle, worker.Department, worker.ManagerWorkerId, managerName,
            worker.StartDate, worker.EndDate, worker.EndReason, worker.Compensation, worker.PayBasis, worker.UserId is not null,
            canSeePersonal ? PeopleMapping.Personal(worker) : null,
            canSeeBank && bank is not null ? PeopleMapping.Bank(bank) : null,
            bank is not null,
            contract is null ? null : PeopleMapping.Summary(contract),
            reports);
    }
}

internal static class PeopleMapping
{
    public static PersonalDetailsDto Personal(Worker worker) =>
        new(worker.Phone, worker.DateOfBirth, worker.Nationality, worker.HomeAddress, worker.EmergencyContactName, worker.EmergencyContactPhone);

    public static BankDetailsDto Bank(BankDetails bank) =>
        new(bank.AccountHolderName, bank.BankName, bank.BankCountryCode, bank.Currency, bank.Masked(), bank.UpdatedAt);

    public static ContractSummaryDto Summary(Contract contract) =>
        new(contract.Id, contract.Kind, contract.Status, contract.CurrentVersion, contract.ActiveVersion, contract.ProbationDays, contract.NoticePeriodDays, contract.PaidLeaveDays);
}

public sealed record UpdateWorkerCommand(Guid WorkerId, string? FirstName, string? LastName, string? Email, string? JobTitle, string? Department, Guid? ManagerWorkerId, DateOnly? PlannedStartDate = null);

/// <summary>
/// Edits the employment record. A change to anything printed in the agreement (name, job title, start date)
/// also issues a new contract version, so the signed text and the system of record never disagree silently.
/// </summary>
public sealed class UpdateWorker(IAppDb db, ICurrentUser currentUser, IAuditLog audit, ContractIssuer contracts, TimeProvider clock) : IUseCase
{
    public async Task Handle(UpdateWorkerCommand command, CancellationToken ct)
    {
        currentUser.Require(Permissions.WorkersManage);
        var worker = await PeopleAccess.WorkerAsync(db, command.WorkerId, ct);
        var today = PeopleAccess.Today(clock);

        var validator = new Validator();
        await HireRules.ValidatePersonAsync(db, validator, command.FirstName, command.LastName, command.Email, command.JobTitle, command.Department, command.ManagerWorkerId, worker.Id, ct);
        var startChanges = command.PlannedStartDate is { } planned && planned != worker.StartDate;
        if (startChanges)
        {
            validator
                .Must(worker.Status is WorkerStatus.Draft or WorkerStatus.Onboarding, "plannedStartDate", "The start date can only change before the worker is active.")
                .Must(command.PlannedStartDate >= today, "plannedStartDate", "The start date cannot be in the past.");
        }

        validator.ThrowIfInvalid();
        if (command.ManagerWorkerId is { } managerId && await ReportsToAsync(managerId, worker.Id, ct))
        {
            throw new ValidationException(new Dictionary<string, string[]> { ["managerWorkerId"] = ["That would create a reporting loop: the chosen manager reports (directly or indirectly) to this person."] });
        }

        var before = new { worker.FullName, worker.JobTitle, worker.StartDate };
        worker.UpdateProfile(command.FirstName!, command.LastName!, command.Email!, command.JobTitle!, command.Department, command.ManagerWorkerId);
        if (startChanges)
        {
            worker.SetPlannedStartDate(command.PlannedStartDate!.Value);
        }

        var changes = new List<string>();
        if (before.FullName != worker.FullName)
        {
            changes.Add("name");
        }

        if (before.JobTitle != worker.JobTitle)
        {
            changes.Add($"job title to {worker.JobTitle}");
        }

        if (before.StartDate != worker.StartDate)
        {
            changes.Add("start date");
        }

        if (changes.Count > 0)
        {
            await contracts.AmendForWorkerChangeAsync(worker, "Updated " + string.Join(", ", changes), null, ct);
        }

        audit.Record("worker.updated", nameof(Worker), worker.Id, $"Updated {worker.FullName}'s record", new { changed = changes });
        await db.SaveChangesAsync(ct);
    }

    /// <summary>Walks up the reporting line from <paramref name="managerId"/>; true if it reaches <paramref name="workerId"/>.</summary>
    private async Task<bool> ReportsToAsync(Guid managerId, Guid workerId, CancellationToken ct)
    {
        Guid? cursor = managerId;
        for (var depth = 0; depth < 25 && cursor is { } id; depth++)
        {
            if (id == workerId)
            {
                return true;
            }

            cursor = await db.Set<Worker>().Where(w => w.Id == id).Select(w => w.ManagerWorkerId).FirstOrDefaultAsync(ct);
        }

        return false;
    }
}

public sealed record ManagerOptionDto(Guid Id, string FullName, string JobTitle);

/// <summary>Candidates for the "manager" drop-down: anyone currently engaged. Bounded — a 5,000-person organization needs a search box, not a longer list.</summary>
public sealed class ListManagerOptions(IAppDb db, ICurrentUser currentUser) : IUseCase
{
    public const int Limit = 500;

    public async Task<IReadOnlyList<ManagerOptionDto>> Handle(CancellationToken ct)
    {
        currentUser.Require(Permissions.WorkersManage);
        return await db.Set<Worker>()
            .Where(w => w.Status == WorkerStatus.Active || w.Status == WorkerStatus.Onboarding || w.Status == WorkerStatus.Offboarding)
            .OrderBy(w => w.LastName).ThenBy(w => w.FirstName).ThenBy(w => w.Id)
            .Take(Limit)
            .Select(w => new ManagerOptionDto(w.Id, w.FirstName + " " + w.LastName, w.JobTitle))
            .ToListAsync(ct);
    }
}

public sealed record TimelineEntryDto(DateTimeOffset OccurredAt, string ActorName, string Action, string Summary);

/// <summary>
/// A worker's history, read straight from the audit log: every People use case records its audit entry against
/// the WORKER (entity type "Worker"), which is what makes this a single indexed query instead of a seven-table union.
/// </summary>
public sealed class GetWorkerTimeline(IAppDb db, ICurrentUser currentUser) : IUseCase
{
    public async Task<PagedResult<TimelineEntryDto>> Handle(Guid workerId, PageRequest page, CancellationToken ct)
    {
        currentUser.Require(Permissions.WorkersRead);
        await PeopleAccess.VisibleWorkerAsync(db, currentUser, workerId, ct);
        return await db.Set<AuditEntry>()
            .Where(a => a.EntityType == nameof(Worker) && a.EntityId == workerId)
            .OrderByDescending(a => a.OccurredAt).ThenByDescending(a => a.Id)
            .Select(a => new TimelineEntryDto(a.OccurredAt, a.ActorName, a.Action, a.Summary))
            .ToPagedAsync(page, ct);
    }
}
