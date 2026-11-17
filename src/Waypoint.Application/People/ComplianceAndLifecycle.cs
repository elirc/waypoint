using Microsoft.EntityFrameworkCore;
using Waypoint.Application.Abstractions;
using Waypoint.Application.Common;
using Waypoint.Domain.Common;
using Waypoint.Domain.Countries;
using Waypoint.Domain.Identity;
using Waypoint.Domain.People;
using Waypoint.Domain.Workforce;

namespace Waypoint.Application.People;

// ───────────────────────────── Compliance ─────────────────────────────

public enum ComplianceView
{
    /// <summary>Everything that needs somebody's attention.</summary>
    Issues,
    Missing,
    Review,
    Expiring,
    Expired,
}

public sealed record ComplianceRowDto(
    Guid RequirementId, Guid WorkerId, string WorkerName, string CountryCode, WorkerStatus WorkerStatus, string DocumentType, string Label,
    ComplianceStatus Status, DateOnly? ExpiresOn, int? DaysLeft, string? LastRejectionReason, DocumentDto? Pending, DocumentDto? Approved);

public sealed record ComplianceSummaryDto(int Missing, int ToReview, int ExpiringSoon, int Expired);

public sealed record ComplianceDto(ComplianceSummaryDto Summary, PagedResult<ComplianceRowDto> Rows);

/// <summary>
/// The compliance view across the workforce. Each tab is a predicate over stored facts plus today's date, so it is
/// filtered, counted and paged by PostgreSQL — never "load every worker and loop".
/// </summary>
public sealed class ListCompliance(IAppDb db, ICurrentUser currentUser, TimeProvider clock) : IUseCase
{
    public async Task<ComplianceDto> Handle(ComplianceView view, string? countryCode, PageRequest page, CancellationToken ct)
    {
        currentUser.Require(Permissions.ComplianceManage);
        var today = PeopleAccess.Today(clock);
        var horizon = today.AddDays(DocumentRequirement.ExpiryWarningDays);

        // Only people who are, or are about to be, working. Drafts have no requirements yet; ended workers no longer need them.
        var live =
            from r in db.Set<DocumentRequirement>().AsNoTracking()
            join w in db.Set<Worker>() on r.WorkerId equals w.Id
            where !r.IsWaived && (w.Status == WorkerStatus.Onboarding || w.Status == WorkerStatus.Active || w.Status == WorkerStatus.Offboarding)
            select new { r, w };
        if (!string.IsNullOrWhiteSpace(countryCode))
        {
            var country = countryCode.Trim().ToUpperInvariant();
            live = live.Where(x => x.w.CountryCode == country);
        }

        // The same predicates as DocumentRequirement.Evaluate, written so SQL can run them. ComplianceTests pins the two together.
        var missing = live.Where(x => x.r.ApprovedDocumentId == null && x.r.Review != RequirementReview.PendingReview);
        var review = live.Where(x => x.r.Review == RequirementReview.PendingReview);
        var expiring = live.Where(x => x.r.ApprovedDocumentId != null && x.r.ExpiresOn != null && x.r.ExpiresOn >= today && x.r.ExpiresOn <= horizon);
        var expired = live.Where(x => x.r.ApprovedDocumentId != null && x.r.ExpiresOn != null && x.r.ExpiresOn < today && x.r.Review != RequirementReview.PendingReview);

        var summary = new ComplianceSummaryDto(await missing.CountAsync(ct), await review.CountAsync(ct), await expiring.CountAsync(ct), await expired.CountAsync(ct));
        var selected = view switch
        {
            ComplianceView.Missing => missing,
            ComplianceView.Review => review,
            ComplianceView.Expiring => expiring,
            ComplianceView.Expired => expired,
            _ => live.Where(x =>
                x.r.Review == RequirementReview.PendingReview
                || x.r.ApprovedDocumentId == null
                || (x.r.ExpiresOn != null && x.r.ExpiresOn <= horizon)),
        };

        var rows = await selected
            .OrderBy(x => x.w.LastName).ThenBy(x => x.w.FirstName).ThenBy(x => x.r.DocumentType).ThenBy(x => x.r.Id)
            .Select(x => new { Requirement = x.r, x.w.FirstName, x.w.LastName, x.w.CountryCode, x.w.Status })
            .ToPagedAsync(page, ct);

        var documentIds = rows.Items.SelectMany(x => new[] { x.Requirement.PendingDocumentId, x.Requirement.ApprovedDocumentId }).OfType<Guid>().ToList();
        var documents = documentIds.Count == 0
            ? new Dictionary<Guid, WorkerDocument>()
            : await db.Set<WorkerDocument>().AsNoTracking().Where(d => documentIds.Contains(d.Id)).ToDictionaryAsync(d => d.Id, ct);
        DocumentDto? Find(Guid? id) => id is { } key && documents.TryGetValue(key, out var document) ? OnboardingReader.Map(document) : null;

        var items = rows.Items.Select(x => new ComplianceRowDto(
            x.Requirement.Id, x.Requirement.WorkerId, $"{x.FirstName} {x.LastName}", x.CountryCode, x.Status, x.Requirement.DocumentType, DocumentTypes.Label(x.Requirement.DocumentType),
            x.Requirement.Evaluate(today), x.Requirement.ExpiresOn, x.Requirement.ExpiresOn is { } expires ? expires.DayNumber - today.DayNumber : null,
            x.Requirement.LastRejectionReason, Find(x.Requirement.PendingDocumentId), Find(x.Requirement.ApprovedDocumentId))).ToList();
        return new ComplianceDto(summary, new PagedResult<ComplianceRowDto>(items, rows.Page, rows.PageSize, rows.TotalCount));
    }
}

// ───────────────────────────── Compensation ─────────────────────────────

public sealed record CompensationChangeDto(
    Guid Id, DateOnly EffectiveFrom, bool IsInitial, Money Previous, PayBasis PreviousBasis, Money New, PayBasis NewBasis,
    string Reason, CompensationChangeStatus Status, string ChangedByName, DateTimeOffset RecordedAt, int? ContractVersion);

public sealed class ListCompensationHistory(IAppDb db, ICurrentUser currentUser) : IUseCase
{
    public async Task<IReadOnlyList<CompensationChangeDto>> Handle(Guid workerId, CancellationToken ct)
    {
        currentUser.Require(Permissions.WorkersRead);
        await PeopleAccess.VisibleWorkerAsync(db, currentUser, workerId, ct);
        var changes = await db.Set<CompensationChange>().AsNoTracking()
            .Where(c => c.WorkerId == workerId)
            .OrderByDescending(c => c.EffectiveFrom).ThenByDescending(c => c.RecordedAt).ThenBy(c => c.Id)
            .Take(100)
            .ToListAsync(ct);
        return changes.Select(c => new CompensationChangeDto(c.Id, c.EffectiveFrom, c.IsInitial, c.Previous, c.PreviousBasis, c.New, c.NewBasis, c.Reason, c.Status, c.ChangedByName, c.RecordedAt, c.ContractVersion)).ToList();
    }
}

/// <param name="Currency">Null keeps the worker's current currency.</param>
/// <param name="PayBasis">Null keeps the worker's current pay basis.</param>
public sealed record ChangeCompensationCommand(Guid WorkerId, decimal? Amount, string? Currency, PayBasis? PayBasis, DateOnly? EffectiveFrom, string? Reason);

/// <summary>
/// Records a pay change with an effective date. Today or earlier: applied now through <see cref="Worker.ChangeCompensation"/>.
/// Later: stored as Scheduled and applied by the daily job when the date arrives — until then <see cref="Worker.Compensation"/>
/// (which payroll reads) still shows the old amount. Either way the agreement is amended in the same transaction.
/// </summary>
public sealed class ChangeCompensation(IAppDb db, ICurrentUser currentUser, IAuditLog audit, INotifier notifier, ContractIssuer contracts, TimeProvider clock) : IUseCase
{
    public const int MaxDaysAhead = 366;

    public async Task<Guid> Handle(ChangeCompensationCommand command, CancellationToken ct)
    {
        currentUser.Require(Permissions.WorkersManage);
        var worker = await PeopleAccess.WorkerAsync(db, command.WorkerId, ct);
        if (currentUser.WorkerId == worker.Id)
        {
            // Nobody sets their own pay (review, chapter 91) — the same rule as approving your own leave or expenses.
            throw new ForbiddenException("You cannot change your own compensation. Ask another HR manager or an admin.");
        }

        var today = PeopleAccess.Today(clock);
        var now = clock.GetUtcNow();
        var currency = string.IsNullOrWhiteSpace(command.Currency) ? worker.Compensation.Currency : command.Currency.Trim().ToUpperInvariant();
        var basis = command.PayBasis ?? worker.PayBasis;

        var validator = new Validator()
            .Must(command.Amount is > 0m and <= EmploymentCostCalculator.MaxAnnualGross, "amount", "Enter an amount greater than zero.")
            .Must(Currencies.IsKnown(currency), "currency", "Choose a supported currency.")
            .Required(command.Reason, "reason", "Reason", 300);
        if (worker.Type == WorkerType.EorEmployee)
        {
            var local = CountryCatalog.Get(worker.CountryCode).Currency;
            validator
                .Must(currency == local, "currency", $"Employees in {worker.CountryCode} are paid in {local}.")
                .Must(basis == PayBasis.Annual, "payBasis", "Employees are paid an annual salary.");
        }
        else
        {
            validator.Must(basis is PayBasis.Monthly or PayBasis.Hourly, "payBasis", "Contractors are paid a monthly or an hourly rate.");
        }

        if (command.EffectiveFrom is not { } effectiveFrom)
        {
            validator.Add("effectiveFrom", "Effective date is required.");
        }
        else
        {
            validator
                .Must(worker.StartDate is not { } start || effectiveFrom >= start, "effectiveFrom", "The change cannot take effect before the start date.")
                .Must(effectiveFrom <= today.AddDays(MaxDaysAhead), "effectiveFrom", "Schedule changes at most one year ahead.")
                .Must(worker.EndDate is not { } end || effectiveFrom <= end, "effectiveFrom", "The change cannot take effect after the last working day.");
        }

        validator.ThrowIfInvalid();
        if (worker.Status == WorkerStatus.Ended)
        {
            throw new ConflictException("Compensation cannot change after the engagement has ended.");
        }

        if (await db.Set<CompensationChange>().AnyAsync(c => c.WorkerId == worker.Id && c.Status == CompensationChangeStatus.Scheduled, ct))
        {
            throw new ConflictException("A compensation change is already scheduled for this worker. Cancel it before recording another.");
        }

        var amount = new Money(command.Amount!.Value, currency);
        var change = CompensationChange.Record(worker, amount, basis, command.EffectiveFrom!.Value, command.Reason!, currentUser.UserId, currentUser.DisplayName, now);
        db.Set<CompensationChange>().Add(change);

        var version = await contracts.AmendForWorkerChangeAsync(worker, $"Compensation changed to {change.New} ({Describe(basis)}) from {change.EffectiveFrom:yyyy-MM-dd}", (change.New, basis, change.EffectiveFrom), ct);
        if (version is { } issued)
        {
            change.LinkContractVersion(issued);
        }

        var appliedNow = change.EffectiveFrom <= today;
        if (appliedNow)
        {
            change.Apply(worker, today, now);
        }

        audit.Record("worker.compensation_changed", nameof(Worker), worker.Id,
            $"{(appliedNow ? "Changed" : "Scheduled a change of")} {worker.FullName}'s compensation from {change.Previous} to {change.New}, effective {change.EffectiveFrom:yyyy-MM-dd}",
            new { from = change.Previous.Amount, to = change.New.Amount, currency, effectiveFrom = change.EffectiveFrom, scheduled = !appliedNow });
        if (version is null)
        {
            // With a live agreement the worker is already notified about the amendment to sign.
            await notifier.NotifyWorkerAsync(worker.Id, "Your compensation is changing", $"New compensation: {change.New} ({Describe(basis)}), effective {change.EffectiveFrom:yyyy-MM-dd}.", "/me/profile", ct);
        }

        await db.SaveChangesAsync(ct);
        return change.Id;
    }

    internal static string Describe(PayBasis basis) => basis switch
    {
        PayBasis.Annual => "per year",
        PayBasis.Monthly => "per month",
        _ => "per hour",
    };
}

public sealed class CancelCompensationChange(IAppDb db, ICurrentUser currentUser, IAuditLog audit, ContractIssuer contracts) : IUseCase
{
    public async Task Handle(Guid changeId, CancellationToken ct)
    {
        currentUser.Require(Permissions.WorkersManage);
        var change = await db.Set<CompensationChange>().FirstOrDefaultAsync(c => c.Id == changeId, ct) ?? throw new NotFoundException("Compensation change");
        var worker = await PeopleAccess.WorkerAsync(db, change.WorkerId, ct);
        change.Cancel();
        if (change.ContractVersion is not null)
        {
            // The amendment that announced the new pay is now wrong: issue a version that states the current pay again.
            await contracts.AmendForWorkerChangeAsync(worker, $"Scheduled compensation change cancelled; compensation remains {worker.Compensation}", null, ct);
        }

        audit.Record("worker.compensation_change_cancelled", nameof(Worker), worker.Id, $"Cancelled the compensation change scheduled for {change.EffectiveFrom:yyyy-MM-dd}");
        await db.SaveChangesAsync(ct);
    }
}

// ───────────────────────────── Offboarding ─────────────────────────────

public sealed record StartOffboardingCommand(Guid WorkerId, OffboardingReason? Reason, DateOnly? NoticeGivenOn, DateOnly? EndDate, bool NoticeWaived, string? Detail);

/// <summary>
/// Active → Offboarding with an agreed last working day. The notice rules are a pure domain policy; this use case
/// gathers its inputs (contract notice, statutory notice, probation, today) and turns problems into field errors.
/// Payroll hears about it through the <c>worker.offboarding_started</c> event — People never calls Pay.
/// </summary>
public sealed class StartOffboarding(IAppDb db, ICurrentUser currentUser, IAuditLog audit, INotifier notifier, TimeProvider clock) : IUseCase
{
    public async Task<Guid> Handle(StartOffboardingCommand command, CancellationToken ct)
    {
        currentUser.Require(Permissions.WorkersManage);
        var worker = await PeopleAccess.WorkerAsync(db, command.WorkerId, ct);
        var today = PeopleAccess.Today(clock);
        new Validator()
            .Must(command.Reason is not null, "reason", "Choose why the engagement is ending.")
            .Must(command.NoticeGivenOn is not null, "noticeGivenOn", "Enter the date notice was given.")
            .Must(command.EndDate is not null, "endDate", "Enter the last working day.")
            .ThrowIfInvalid();
        if (worker.Status != WorkerStatus.Active)
        {
            throw new ConflictException($"Only an active worker can be offboarded; {worker.FullName} is {worker.Status.ToString().ToLowerInvariant()}.");
        }

        var contract = await db.Set<Contract>().AsNoTracking().FirstOrDefaultAsync(c => c.WorkerId == worker.Id, ct);
        var country = CountryCatalog.Find(worker.CountryCode);
        var request = new OffboardingRequest(
            worker.Type, command.Reason!.Value, command.NoticeGivenOn!.Value, command.EndDate!.Value, worker.StartDate,
            contract?.NoticePeriodDays ?? country?.NoticePeriodDays ?? 0,
            worker.Type == WorkerType.EorEmployee ? country?.NoticePeriodDays ?? 0 : 0,
            contract?.ProbationDays ?? 0, command.NoticeWaived, command.Detail);
        OffboardingPolicy.Validate(request, today).Throw();

        var offboarding = OffboardingCase.Start(worker.OrganizationId, worker.Id, request, currentUser.DisplayName);
        db.Set<OffboardingCase>().Add(offboarding);
        worker.BeginOffboarding(request.EndDate, offboarding.Summary());
        var order = 0;
        foreach (var (kind, title, required) in ChecklistKinds.Offboarding)
        {
            order += 10;
            db.Set<ChecklistItem>().Add(ChecklistItem.Create(worker.OrganizationId, worker.Id, ChecklistPhase.Offboarding, offboarding.Id, kind, title, required, false, order));
        }

        audit.Record("worker.offboarding_started", nameof(Worker), worker.Id, $"Started offboarding {worker.FullName} ({OffboardingCase.Label(request.Reason).ToLowerInvariant()}); last working day {request.EndDate:yyyy-MM-dd}", new { reason = request.Reason, endDate = request.EndDate, noticeGivenOn = request.NoticeGivenOn, noticeWaived = request.NoticeWaived });
        await notifier.NotifyWorkerAsync(worker.Id, "Your last working day is confirmed", $"Your engagement ends on {PeopleAccess.Show(request.EndDate)}. HR will be in touch about next steps.", "/me/profile", ct);
        await db.SaveChangesAsync(ct);
        return offboarding.Id;
    }
}

public sealed class CancelOffboarding(IAppDb db, ICurrentUser currentUser, IAuditLog audit, INotifier notifier, TimeProvider clock) : IUseCase
{
    public async Task Handle(Guid workerId, CancellationToken ct)
    {
        currentUser.Require(Permissions.WorkersManage);
        var worker = await PeopleAccess.WorkerAsync(db, workerId, ct);
        worker.CancelOffboarding();
        var offboarding = await db.Set<OffboardingCase>().FirstOrDefaultAsync(c => c.WorkerId == workerId && c.Status == OffboardingStatus.InProgress, ct);
        offboarding?.Cancel(clock.GetUtcNow());
        audit.Record("worker.offboarding_cancelled", nameof(Worker), worker.Id, $"Cancelled offboarding; {worker.FullName} stays active");
        await notifier.NotifyWorkerAsync(worker.Id, "Your offboarding was cancelled", "Your engagement continues as before.", "/me/profile", ct);
        await db.SaveChangesAsync(ct);
    }
}

public sealed class GetOffboarding(IAppDb db, ICurrentUser currentUser) : IUseCase
{
    /// <summary>The worker's most recent offboarding case with its checklist, or null if they were never offboarded.</summary>
    public async Task<OffboardingDto?> Handle(Guid workerId, CancellationToken ct)
    {
        currentUser.Require(Permissions.WorkersRead);
        await PeopleAccess.VisibleWorkerAsync(db, currentUser, workerId, ct);
        var offboarding = await db.Set<OffboardingCase>().AsNoTracking()
            .Where(c => c.WorkerId == workerId && c.Status != OffboardingStatus.Cancelled)
            .OrderByDescending(c => c.CreatedAt).ThenBy(c => c.Id)
            .FirstOrDefaultAsync(ct);
        if (offboarding is null)
        {
            return null;
        }

        var items = await db.Set<ChecklistItem>().AsNoTracking()
            .Where(i => i.CaseId == offboarding.Id)
            .OrderBy(i => i.SortOrder).ThenBy(i => i.Id)
            .ToListAsync(ct);
        return new OffboardingDto(offboarding.Id, offboarding.Reason, offboarding.Detail, offboarding.NoticeGivenOn, offboarding.EndDate, offboarding.NoticeWaived, offboarding.Status, offboarding.StartedByName, items.Select(OnboardingReader.Map).ToList());
    }
}

public sealed record SetChecklistItemCommand(Guid ItemId, bool Done);

/// <summary>Ticks or unticks a manual checklist item (the offboarding list). System-tracked items cannot be ticked by hand.</summary>
public sealed class SetChecklistItem(IAppDb db, ICurrentUser currentUser, IAuditLog audit, TimeProvider clock) : IUseCase
{
    public async Task Handle(SetChecklistItemCommand command, CancellationToken ct)
    {
        currentUser.Require(Permissions.WorkersManage);
        var item = await db.Set<ChecklistItem>().FirstOrDefaultAsync(i => i.Id == command.ItemId, ct) ?? throw new NotFoundException("Checklist item");
        if (item.IsSystemTracked)
        {
            throw new ConflictException("This task completes itself when the worker finishes it.");
        }

        if (command.Done)
        {
            item.Complete(clock.GetUtcNow(), currentUser.DisplayName);
        }
        else
        {
            item.Reopen();
        }

        audit.Record(command.Done ? "checklist.completed" : "checklist.reopened", nameof(Worker), item.WorkerId, $"{(command.Done ? "Completed" : "Reopened")}: {item.Title}");
        await db.SaveChangesAsync(ct);
    }
}

// ───────────────────────────── Scheduled work ─────────────────────────────

public sealed record PeopleJobsResult(int WorkersEnded, int CompensationChangesApplied, int ExpiryNotices, int RequirementsCreated);

/// <summary>
/// The People module's daily housekeeping for ONE organization (the tenant must already be pinned):
/// end engagements whose last day has passed, apply pay changes that have come due, backfill document requirements,
/// and send document-expiry reminders.
/// <para>
/// <paramref name="today"/> is a parameter, not read from the clock, so a test can ask "what happens on 1 March?"
/// Every step is idempotent — each acts only on rows still in the "before" state — so running the job twice, or
/// on two servers at once, changes nothing the second time.
/// </para>
/// Called by the hosted service with no user (system); a signed-in caller needs <c>org.manage</c>.
/// </summary>
public sealed class RunPeopleJobs(IAppDb db, ICurrentUser currentUser, ITenantContext tenant, IAuditLog audit, INotifier notifier, TimeProvider clock) : IUseCase
{
    public const int BatchSize = 200;

    public async Task<PeopleJobsResult> Handle(DateOnly today, CancellationToken ct)
    {
        if (currentUser.IsAuthenticated)
        {
            currentUser.Require(Permissions.OrgManage);
        }

        if (tenant.OrganizationId is null)
        {
            throw new InvalidOperationException("RunPeopleJobs needs a tenant. Pin one with ITenantContext.Use.");
        }

        var now = clock.GetUtcNow();
        var ended = await EndDueWorkersAsync(today, now, ct);
        var applied = await ApplyDueCompensationAsync(today, now, ct);
        var created = await BackfillRequirementsAsync(ct);
        var notices = await SendExpiryNoticesAsync(today, ct);
        await db.SaveChangesAsync(ct);
        return new PeopleJobsResult(ended, applied, notices, created);
    }

    /// <summary>The end date is the LAST WORKING DAY, so the engagement ends once that day is over: strictly after it.</summary>
    private async Task<int> EndDueWorkersAsync(DateOnly today, DateTimeOffset now, CancellationToken ct)
    {
        var due = await db.Set<Worker>()
            .Where(w => w.Status == WorkerStatus.Offboarding && w.EndDate != null && w.EndDate < today)
            .OrderBy(w => w.EndDate).ThenBy(w => w.Id)
            .Take(BatchSize)
            .ToListAsync(ct);
        if (due.Count == 0)
        {
            return 0;
        }

        var ids = due.Select(w => w.Id).ToList();
        var contracts = await db.Set<Contract>().Where(c => ids.Contains(c.WorkerId)).ToListAsync(ct);
        var cases = await db.Set<OffboardingCase>().Where(c => ids.Contains(c.WorkerId) && c.Status == OffboardingStatus.InProgress).ToListAsync(ct);
        var pendingChanges = await db.Set<CompensationChange>().Where(c => ids.Contains(c.WorkerId) && c.Status == CompensationChangeStatus.Scheduled).ToListAsync(ct);
        foreach (var worker in due)
        {
            worker.End();
            var contract = contracts.FirstOrDefault(c => c.WorkerId == worker.Id);
            if (contract is not null && contract.Status != ContractStatus.Terminated)
            {
                contract.Terminate(now, worker.EndReason ?? "Engagement ended");
            }

            cases.FirstOrDefault(c => c.WorkerId == worker.Id)?.Complete(now);
            foreach (var change in pendingChanges.Where(c => c.WorkerId == worker.Id))
            {
                change.Cancel();
            }

            audit.Record("worker.ended", nameof(Worker), worker.Id, $"{worker.FullName}'s engagement ended on {worker.EndDate:yyyy-MM-dd}");
            await notifier.NotifyPermissionAsync(Permissions.WorkersManage, "Engagement ended", $"{worker.FullName}'s last working day was {PeopleAccess.Show(worker.EndDate!.Value)}. Check the offboarding checklist.", $"/people/{worker.Id}", ct);
        }

        return due.Count;
    }

    private async Task<int> ApplyDueCompensationAsync(DateOnly today, DateTimeOffset now, CancellationToken ct)
    {
        var due = await db.Set<CompensationChange>()
            .Where(c => c.Status == CompensationChangeStatus.Scheduled && c.EffectiveFrom <= today)
            .OrderBy(c => c.EffectiveFrom).ThenBy(c => c.Id)
            .Take(BatchSize)
            .ToListAsync(ct);
        if (due.Count == 0)
        {
            return 0;
        }

        var workerIds = due.Select(c => c.WorkerId).ToList();
        var workers = await db.Set<Worker>().Where(w => workerIds.Contains(w.Id)).ToDictionaryAsync(w => w.Id, ct);
        var applied = 0;
        foreach (var change in due)
        {
            var worker = workers[change.WorkerId];
            if (worker.Status == WorkerStatus.Ended)
            {
                change.Cancel();
                continue;
            }

            change.Apply(worker, today, now);
            audit.Record("worker.compensation_changed", nameof(Worker), worker.Id, $"Scheduled compensation change took effect: {change.Previous} to {change.New}", new { from = change.Previous.Amount, to = change.New.Amount, currency = change.New.Currency, effectiveFrom = change.EffectiveFrom });
            applied++;
        }

        return applied;
    }

    /// <summary>Workers who reached Onboarding/Active without going through <see cref="StartOnboarding"/> (imports, seed data) still get their country's requirements.</summary>
    private async Task<int> BackfillRequirementsAsync(CancellationToken ct)
    {
        var workers = await db.Set<Worker>()
            .Where(w => (w.Status == WorkerStatus.Onboarding || w.Status == WorkerStatus.Active || w.Status == WorkerStatus.Offboarding)
                && !db.Set<DocumentRequirement>().Any(r => r.WorkerId == w.Id))
            .OrderBy(w => w.Id)
            .Take(BatchSize)
            .ToListAsync(ct);
        var created = 0;
        foreach (var worker in workers)
        {
            created += await OnboardingSetup.EnsureRequirementsAsync(db, worker, ct);
        }

        return created;
    }

    private async Task<int> SendExpiryNoticesAsync(DateOnly today, CancellationToken ct)
    {
        var horizon = today.AddDays(WorkerDocument.NoticeDays[0]);
        var candidates = await (
            from d in db.Set<WorkerDocument>()
            join r in db.Set<DocumentRequirement>() on (Guid?)d.Id equals r.ApprovedDocumentId
            join w in db.Set<Worker>() on d.WorkerId equals w.Id
            where d.Status == DocumentStatus.Approved && d.ExpiresOn != null && d.ExpiresOn <= horizon && d.ExpiryNoticeStage < 4
                && !r.IsWaived && w.Status != WorkerStatus.Ended && w.Status != WorkerStatus.Draft
            orderby d.ExpiresOn, d.Id
            select new { Document = d, w.FirstName, w.LastName }).Take(BatchSize).ToListAsync(ct);

        var sent = 0;
        foreach (var candidate in candidates)
        {
            var document = candidate.Document;
            var stage = document.NoticeStageDue(today);
            if (stage <= document.ExpiryNoticeStage)
            {
                continue; // this reminder already went out
            }

            var label = DocumentTypes.Label(document.DocumentType);
            var name = $"{candidate.FirstName} {candidate.LastName}";
            var date = PeopleAccess.Show(document.ExpiresOn!.Value);
            var when = stage == 4 ? $"expired on {date}" : $"expires on {date}";
            await notifier.NotifyWorkerAsync(document.WorkerId, stage == 4 ? "A document has expired" : "A document is expiring", $"Your {label.ToLowerInvariant()} {when}. Please upload a current one.", "/me/profile?tab=documents", ct);
            await notifier.NotifyPermissionAsync(Permissions.ComplianceManage, stage == 4 ? "Document expired" : "Document expiring", $"{name}: {label.ToLowerInvariant()} {when}.", stage == 4 ? "/compliance?status=expired" : "/compliance?status=expiring", ct);
            document.MarkNotified(stage);
            sent++;
        }

        return sent;
    }
}

// ───────────────────────────── Dashboards ─────────────────────────────

public sealed class PeopleDashboard(IAppDb db, ICurrentUser currentUser, TimeProvider clock) : IDashboardContributor
{
    public async Task<DashboardContribution> GetAsync(DashboardAudience audience, CancellationToken ct) =>
        audience == DashboardAudience.Worker ? await ForWorkerAsync(ct) : await ForOrganizationAsync(ct);

    private async Task<DashboardContribution> ForOrganizationAsync(CancellationToken ct)
    {
        if (!currentUser.Can(Permissions.WorkersRead))
        {
            return DashboardContribution.Empty;
        }

        var today = PeopleAccess.Today(clock);
        var visible = PeopleAccess.VisibleWorkers(db, currentUser);
        var byStatus = await visible.GroupBy(w => w.Status).Select(g => new { Status = g.Key, Count = g.Count() }).ToListAsync(ct);
        int Count(WorkerStatus status) => byStatus.FirstOrDefault(s => s.Status == status)?.Count ?? 0;
        var countries = await visible.Where(w => w.Status == WorkerStatus.Active || w.Status == WorkerStatus.Offboarding).Select(w => w.CountryCode).Distinct().CountAsync(ct);

        var teamLabel = currentUser.Role == OrgRole.PeopleManager ? "Direct reports" : "Active workers";
        var stats = new List<DashboardStat>
        {
            new(teamLabel, (Count(WorkerStatus.Active) + Count(WorkerStatus.Offboarding)).ToString(System.Globalization.CultureInfo.InvariantCulture), $"in {countries} {(countries == 1 ? "country" : "countries")}", "/people?status=Active", 10),
            new("Onboarding", Count(WorkerStatus.Onboarding).ToString(System.Globalization.CultureInfo.InvariantCulture), "people being set up", currentUser.Can(Permissions.WorkersManage) ? "/onboarding" : "/people?status=Onboarding", 11),
        };

        var actions = new List<DashboardAction>();
        if (currentUser.Can(Permissions.WorkersManage))
        {
            actions.Add(new("Hire drafts to finish", "/hire", await db.Set<HireDraft>().CountAsync(d => d.Status == HireDraftStatus.InProgress, ct), 12));
            actions.Add(new("Hires waiting for onboarding to start", "/people?status=Draft", Count(WorkerStatus.Draft), 13));
            if (Count(WorkerStatus.Offboarding) > 0)
            {
                stats.Add(new("Offboarding", Count(WorkerStatus.Offboarding).ToString(System.Globalization.CultureInfo.InvariantCulture), "leaving soon", "/people?status=Offboarding", 12));
            }
        }

        if (currentUser.Can(Permissions.ContractsManage))
        {
            actions.Add(new("Agreements to countersign", "/contracts?status=AwaitingCountersignature", await db.Set<Contract>().CountAsync(c => c.Status == ContractStatus.AwaitingCountersignature, ct), 10));
        }

        if (currentUser.Can(Permissions.ComplianceManage))
        {
            var horizon = today.AddDays(DocumentRequirement.ExpiryWarningDays);
            var live =
                from r in db.Set<DocumentRequirement>()
                join w in db.Set<Worker>() on r.WorkerId equals w.Id
                where !r.IsWaived && (w.Status == WorkerStatus.Onboarding || w.Status == WorkerStatus.Active || w.Status == WorkerStatus.Offboarding)
                select r;
            actions.Add(new("Documents to review", "/compliance?status=review", await live.CountAsync(r => r.Review == RequirementReview.PendingReview, ct), 11));
            actions.Add(new("Documents expired or expiring soon", "/compliance?status=expiring", await live.CountAsync(r => r.ApprovedDocumentId != null && r.ExpiresOn != null && r.ExpiresOn <= horizon, ct), 14));
        }

        return new DashboardContribution(stats, actions);
    }

    private async Task<DashboardContribution> ForWorkerAsync(CancellationToken ct)
    {
        if (currentUser.WorkerId is not { } workerId)
        {
            return DashboardContribution.Empty;
        }

        var worker = await db.Set<Worker>().AsNoTracking().FirstOrDefaultAsync(w => w.Id == workerId, ct);
        if (worker is null)
        {
            return DashboardContribution.Empty;
        }

        var today = PeopleAccess.Today(clock);
        var progress = (await OnboardingReader.BuildAsync(db, [worker], today, ct))[workerId];
        var stats = new List<DashboardStat>
        {
            new("Status", Label(worker.Status), worker.JobTitle, "/me/profile", 10),
        };
        if (worker.Status is WorkerStatus.Draft or WorkerStatus.Onboarding && worker.StartDate is { } start)
        {
            stats.Add(new("Start date", start.ToString("d MMM yyyy", System.Globalization.CultureInfo.InvariantCulture), null, "/me/profile", 11));
        }

        if (worker.Status == WorkerStatus.Offboarding && worker.EndDate is { } end)
        {
            stats.Add(new("Last working day", end.ToString("d MMM yyyy", System.Globalization.CultureInfo.InvariantCulture), null, "/me/profile", 11));
        }

        var actions = new List<DashboardAction>();
        if (worker.Status != WorkerStatus.Ended)
        {
            foreach (var task in progress.Tasks.Where(t => t.Status != ChecklistStatus.Done))
            {
                var tab = task.Kind switch
                {
                    ChecklistKinds.PersonalDetails => "details",
                    ChecklistKinds.BankDetails => "bank",
                    _ => "contract",
                };
                // A draft agreement is not visible to the worker yet, so there is nothing for them to sign.
                if (task.Kind != ChecklistKinds.SignContract || progress.ContractStatus == ContractStatus.AwaitingSignature)
                {
                    actions.Add(new(task.Title, $"/me/profile?tab={tab}", 1, 10));
                }
            }

            if (!progress.Started && progress.ContractStatus == ContractStatus.AwaitingSignature)
            {
                actions.Add(new("Sign the agreement", "/me/profile?tab=contract", 1, 10));
            }

            var toUpload = progress.Requirements.Count(r => r.Status is ComplianceStatus.Missing or ComplianceStatus.Rejected or ComplianceStatus.Expired);
            actions.Add(new(toUpload == 1 ? "Upload a document" : "Upload documents", "/me/profile?tab=documents", toUpload, 11));
            var expiring = progress.Requirements.Count(r => r.Status == ComplianceStatus.ExpiringSoon && r.Pending is null);
            actions.Add(new("Renew a document that expires soon", "/me/profile?tab=documents", expiring, 12));
        }

        return new DashboardContribution(stats, actions);
    }

    private static string Label(WorkerStatus status) => status switch
    {
        WorkerStatus.Draft => "Being set up",
        _ => status.ToString(),
    };
}
