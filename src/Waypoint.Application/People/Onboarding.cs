using Microsoft.EntityFrameworkCore;
using Waypoint.Application.Abstractions;
using Waypoint.Application.Common;
using Waypoint.Application.Identity;
using Waypoint.Domain.Countries;
using Waypoint.Domain.Identity;
using Waypoint.Domain.People;
using Waypoint.Domain.Workforce;

namespace Waypoint.Application.People;

public sealed record ChecklistItemDto(Guid Id, string Kind, string Title, bool IsRequired, bool IsSystemTracked, ChecklistStatus Status, DateTimeOffset? CompletedAt, string? CompletedByName);

public sealed record DocumentDto(
    Guid Id, Guid FileId, string DocumentType, string FileName, DocumentStatus Status, DateOnly? ExpiresOn,
    DateTimeOffset UploadedAt, string UploadedByName, DateTimeOffset? ReviewedAt, string? ReviewedByName, string? RejectionReason);

public sealed record RequirementDto(
    Guid Id, Guid WorkerId, string DocumentType, string Label, string Help, bool ExpiryRequired, ComplianceStatus Status,
    DateOnly? ExpiresOn, bool IsWaived, string? WaivedReason, string? LastRejectionReason, DocumentDto? Pending, DocumentDto? Approved);

/// <param name="WaitingOn">Human-readable blockers. Empty (and <paramref name="Started"/>) means the worker can be activated.</param>
public sealed record OnboardingProgressDto(
    bool Started, IReadOnlyList<ChecklistItemDto> Tasks, IReadOnlyList<RequirementDto> Requirements, ContractStatus? ContractStatus,
    IReadOnlyList<string> WaitingOn, int Done, int Total)
{
    public bool ReadyToActivate => Started && WaitingOn.Count == 0;
}

/// <summary>
/// Builds the onboarding picture for a set of workers with a FIXED number of queries (four), however many
/// workers are on the page. The pipeline, the profile, the worker's own page and the activation gate all use
/// this one function, so "what is this person waiting on" has exactly one definition.
/// </summary>
internal static class OnboardingReader
{
    public static async Task<Dictionary<Guid, OnboardingProgressDto>> BuildAsync(IAppDb db, IReadOnlyCollection<Worker> workers, DateOnly today, CancellationToken ct)
    {
        var ids = workers.Select(w => w.Id).ToList();
        var items = await db.Set<ChecklistItem>().AsNoTracking()
            .Where(i => ids.Contains(i.WorkerId) && i.Phase == ChecklistPhase.Onboarding)
            .OrderBy(i => i.SortOrder).ThenBy(i => i.Id)
            .ToListAsync(ct);
        var requirements = await RequirementsAsync(db, ids, today, ct);
        var contracts = await db.Set<Contract>().AsNoTracking().Where(c => ids.Contains(c.WorkerId)).ToDictionaryAsync(c => c.WorkerId, ct);

        var result = new Dictionary<Guid, OnboardingProgressDto>();
        foreach (var worker in workers)
        {
            var tasks = items.Where(i => i.WorkerId == worker.Id).Select(Map).ToList();
            var required = requirements.Where(r => r.WorkerId == worker.Id).ToList();
            contracts.TryGetValue(worker.Id, out var contract);

            var waiting = new List<string>();
            waiting.AddRange(tasks.Where(t => t.IsRequired && t.Status != ChecklistStatus.Done).Select(t => t.Title));
            waiting.AddRange(required.Where(r => r.Status is not (ComplianceStatus.Valid or ComplianceStatus.ExpiringSoon or ComplianceStatus.Waived)).Select(r => r.Status switch
            {
                ComplianceStatus.PendingReview => $"HR to review: {r.Label}",
                ComplianceStatus.Rejected => $"Upload again: {r.Label}",
                ComplianceStatus.Expired => $"Expired: {r.Label}",
                _ => $"Upload: {r.Label}",
            }));
            switch (contract?.Status)
            {
                case null:
                    waiting.Add("Create an agreement");
                    break;
                case ContractStatus.Draft:
                    waiting.Add("Send the agreement for signature");
                    break;
                case ContractStatus.AwaitingCountersignature:
                    waiting.Add("Company to countersign the agreement");
                    break;
                case ContractStatus.Terminated:
                    waiting.Add("The agreement was terminated");
                    break;
            }

            if (worker.StartDate is null)
            {
                waiting.Add("Set a start date");
            }

            var done = tasks.Count(t => t.Status == ChecklistStatus.Done) + required.Count(r => r.Status is ComplianceStatus.Valid or ComplianceStatus.ExpiringSoon or ComplianceStatus.Waived);
            result[worker.Id] = new OnboardingProgressDto(tasks.Count > 0, tasks, required, contract?.Status, waiting, done, tasks.Count + required.Count);
        }

        return result;
    }

    public static async Task<List<RequirementDto>> RequirementsAsync(IAppDb db, IReadOnlyCollection<Guid> workerIds, DateOnly today, CancellationToken ct)
    {
        var ids = workerIds.ToList();
        var requirements = await db.Set<DocumentRequirement>().AsNoTracking()
            .Where(r => ids.Contains(r.WorkerId))
            .OrderBy(r => r.DocumentType).ThenBy(r => r.Id)
            .ToListAsync(ct);
        var documentIds = requirements.SelectMany(r => new[] { r.PendingDocumentId, r.ApprovedDocumentId }).OfType<Guid>().ToList();
        var documents = documentIds.Count == 0
            ? new Dictionary<Guid, WorkerDocument>()
            : await db.Set<WorkerDocument>().AsNoTracking().Where(d => documentIds.Contains(d.Id)).ToDictionaryAsync(d => d.Id, ct);

        DocumentDto? Find(Guid? id) => id is { } key && documents.TryGetValue(key, out var document) ? Map(document) : null;
        return requirements.Select(r => new RequirementDto(
            r.Id, r.WorkerId, r.DocumentType, DocumentTypes.Label(r.DocumentType), DocumentTypes.Help(r.DocumentType), DocumentTypes.ExpiryRequired(r.DocumentType),
            r.Evaluate(today), r.ExpiresOn, r.IsWaived, r.WaivedReason, r.LastRejectionReason, Find(r.PendingDocumentId), Find(r.ApprovedDocumentId))).ToList();
    }

    public static ChecklistItemDto Map(ChecklistItem i) => new(i.Id, i.Kind, i.Title, i.IsRequired, i.IsSystemTracked, i.Status, i.CompletedAt, i.CompletedByName);

    public static DocumentDto Map(WorkerDocument d) => new(d.Id, d.FileId, d.DocumentType, d.FileName, d.Status, d.ExpiresOn, d.UploadedAt, d.UploadedByName, d.ReviewedAt, d.ReviewedByName, d.RejectionReason);
}

/// <summary>Ticks or reopens a system-tracked onboarding task inside the caller's unit of work. A worker who is not onboarding has no such task: nothing happens.</summary>
internal static class OnboardingSync
{
    public static async Task SetAsync(IAppDb db, Guid workerId, string kind, bool done, DateTimeOffset now, string byName, CancellationToken ct)
    {
        var item = await db.Set<ChecklistItem>().FirstOrDefaultAsync(i => i.WorkerId == workerId && i.Phase == ChecklistPhase.Onboarding && i.Kind == kind, ct);
        if (item is null)
        {
            return;
        }

        if (done)
        {
            item.Complete(now, byName);
        }
        else
        {
            item.Reopen();
        }
    }
}

/// <param name="InvitationPath">Single-use portal link for the worker. Shown once to HR in case the email does not arrive. Null when an existing login was linked instead.</param>
public sealed record OnboardingStarted(string? InvitationPath, bool LinkedExistingLogin);

/// <summary>
/// Draft → Onboarding: sends the agreement, creates the checklist and the document requirements, and invites the
/// worker to the portal through the foundation's <see cref="InviteMember"/>. All of it is ONE SaveChanges —
/// InviteMember saves the shared DbContext, which flushes everything this use case has queued.
/// </summary>
public sealed class StartOnboarding(IAppDb db, ICurrentUser currentUser, IAuditLog audit, INotifier notifier, InviteMember invite, ContractIssuer contracts, TimeProvider clock) : IUseCase
{
    public async Task<OnboardingStarted> Handle(Guid workerId, CancellationToken ct)
    {
        currentUser.Require(Permissions.WorkersManage);
        currentUser.RequireUserId();
        var worker = await PeopleAccess.WorkerAsync(db, workerId, ct);
        var now = clock.GetUtcNow();
        worker.StartOnboarding();

        var contract = await db.Set<Contract>().FirstOrDefaultAsync(c => c.WorkerId == workerId, ct);
        if (contract is null)
        {
            // Workers created outside the hire flow (imports, the foundation seeder) get an agreement on statutory defaults.
            var kind = worker.Type == WorkerType.EorEmployee ? ContractKind.Employment : ContractKind.Contractor;
            var defaults = ContractTermsPolicy.Defaults(worker.Type, CountryCatalog.Find(worker.CountryCode));
            contract = Contract.Draft(worker.OrganizationId, worker.Id, kind, defaults with { ScopeOfWork = kind == ContractKind.Contractor ? worker.JobTitle : null });
            db.Set<Contract>().Add(contract);
            await contracts.IssueVersionAsync(contract, worker, "Initial agreement", null, ct);
        }

        if (contract.Status == ContractStatus.Terminated)
        {
            throw new ConflictException("The agreement with this worker was terminated. Create a new hire instead.");
        }

        if (contract.Status == ContractStatus.Draft)
        {
            contract.Send(now);
        }

        await OnboardingSetup.EnsureAsync(db, worker, ct);
        audit.Record("worker.onboarding_started", nameof(Worker), worker.Id, $"Started onboarding {worker.FullName}");

        var organizationId = currentUser.OrganizationId;
        var existing = await (
            from m in db.Set<Membership>()
            join u in db.Set<User>() on m.UserId equals u.Id
            where m.OrganizationId == organizationId && u.Email == worker.Email
            select m).FirstOrDefaultAsync(ct);
        if (existing is null)
        {
            var created = await invite.Handle(new InviteMemberCommand(worker.Email, worker.FullName, OrgRole.Worker, worker.Id), ct);
            return new OnboardingStarted(created.AcceptPath, false);
        }

        // The person already signs in to this organization (a staff member being put on payroll): link, do not invite.
        if (existing.WorkerId is { } linked && linked != worker.Id)
        {
            throw new ConflictException("That email address is already the login of another worker.");
        }

        existing.LinkWorker(worker.Id);
        worker.LinkUser(existing.UserId);
        await notifier.NotifyUserAsync(existing.UserId, "Complete your onboarding", "Add your details, upload your documents and sign your agreement.", "/me/profile", ct);
        await db.SaveChangesAsync(ct);
        return new OnboardingStarted(null, true);
    }
}

internal static class OnboardingSetup
{
    /// <summary>Creates the standard tasks and the country's document requirements. Idempotent: existing rows are kept.</summary>
    public static async Task<int> EnsureAsync(IAppDb db, Worker worker, CancellationToken ct)
    {
        var created = 0;
        var existingKinds = await db.Set<ChecklistItem>().Where(i => i.WorkerId == worker.Id && i.Phase == ChecklistPhase.Onboarding).Select(i => i.Kind).ToListAsync(ct);
        var order = 0;
        foreach (var (kind, title) in ChecklistKinds.Onboarding)
        {
            order += 10;
            if (!existingKinds.Contains(kind))
            {
                db.Set<ChecklistItem>().Add(ChecklistItem.Create(worker.OrganizationId, worker.Id, ChecklistPhase.Onboarding, null, kind, title, true, true, order));
                created++;
            }
        }

        created += await EnsureRequirementsAsync(db, worker, ct);
        return created;
    }

    public static async Task<int> EnsureRequirementsAsync(IAppDb db, Worker worker, CancellationToken ct)
    {
        var existing = await db.Set<DocumentRequirement>().Where(r => r.WorkerId == worker.Id).Select(r => r.DocumentType).ToListAsync(ct);
        var missing = DocumentTypes.RequiredFor(CountryCatalog.Find(worker.CountryCode)).Where(type => !existing.Contains(type)).ToList();
        foreach (var type in missing)
        {
            db.Set<DocumentRequirement>().Add(DocumentRequirement.Create(worker.OrganizationId, worker.Id, type));
        }

        return missing.Count;
    }
}

public sealed class ResendWorkerInvitation(IAppDb db, ICurrentUser currentUser, InviteMember invite) : IUseCase
{
    public async Task<string> Handle(Guid workerId, CancellationToken ct)
    {
        currentUser.Require(Permissions.WorkersManage);
        var worker = await PeopleAccess.WorkerAsync(db, workerId, ct);
        if (worker.UserId is not null)
        {
            throw new ConflictException($"{worker.FullName} already has a login.");
        }

        if (worker.Status is WorkerStatus.Draft or WorkerStatus.Ended)
        {
            throw new ConflictException("Invitations are sent to workers who are onboarding or engaged.");
        }

        // InviteMember revokes the previous pending invitation, so only the newest link works.
        var created = await invite.Handle(new InviteMemberCommand(worker.Email, worker.FullName, OrgRole.Worker, worker.Id), ct);
        return created.AcceptPath;
    }
}

public sealed record OnboardingRowDto(Guid WorkerId, string FullName, string CountryCode, string JobTitle, WorkerType Type, DateOnly? StartDate, bool HasLogin, OnboardingProgressDto Progress);

/// <summary>The onboarding pipeline: everyone in Onboarding, soonest start date first, with what each is waiting on.</summary>
public sealed class ListOnboarding(IAppDb db, ICurrentUser currentUser, TimeProvider clock) : IUseCase
{
    public async Task<PagedResult<OnboardingRowDto>> Handle(PageRequest page, CancellationToken ct)
    {
        currentUser.Require(Permissions.WorkersManage);
        var workers = await db.Set<Worker>().AsNoTracking()
            .Where(w => w.Status == WorkerStatus.Onboarding)
            .OrderBy(w => w.StartDate).ThenBy(w => w.LastName).ThenBy(w => w.Id)
            .ToPagedAsync(page, ct);
        var progress = await OnboardingReader.BuildAsync(db, workers.Items, PeopleAccess.Today(clock), ct);
        var rows = workers.Items.Select(w => new OnboardingRowDto(w.Id, w.FullName, w.CountryCode, w.JobTitle, w.Type, w.StartDate, w.UserId is not null, progress[w.Id])).ToList();
        return new PagedResult<OnboardingRowDto>(rows, workers.Page, workers.PageSize, workers.TotalCount);
    }
}

public sealed class GetOnboardingProgress(IAppDb db, ICurrentUser currentUser, TimeProvider clock) : IUseCase
{
    public async Task<OnboardingProgressDto> Handle(Guid workerId, CancellationToken ct)
    {
        currentUser.Require(Permissions.WorkersRead);
        var worker = await PeopleAccess.VisibleWorkers(db, currentUser).AsNoTracking().FirstOrDefaultAsync(w => w.Id == workerId, ct) ?? throw new NotFoundException("Worker");
        return (await OnboardingReader.BuildAsync(db, [worker], PeopleAccess.Today(clock), ct))[worker.Id];
    }
}

/// <summary>
/// Onboarding → Active. The gate is checked HERE, on the server, against current rows — the "Activate" button being
/// visible on a page that was loaded five minutes ago proves nothing.
/// </summary>
public sealed class ActivateWorker(IAppDb db, ICurrentUser currentUser, IAuditLog audit, INotifier notifier, TimeProvider clock) : IUseCase
{
    public async Task Handle(Guid workerId, CancellationToken ct)
    {
        currentUser.Require(Permissions.WorkersManage);
        var worker = await PeopleAccess.WorkerAsync(db, workerId, ct);
        if (worker.Status != WorkerStatus.Onboarding)
        {
            throw new ConflictException($"Only a worker who is onboarding can be activated; {worker.FullName} is {worker.Status.ToString().ToLowerInvariant()}.");
        }

        var progress = (await OnboardingReader.BuildAsync(db, [worker], PeopleAccess.Today(clock), ct))[worker.Id];
        if (!progress.ReadyToActivate)
        {
            var blockers = progress.Started ? string.Join("; ", progress.WaitingOn) : "onboarding has no checklist yet";
            throw new ConflictException($"{worker.FullName} cannot be activated yet. Still waiting on: {blockers}.");
        }

        worker.Activate(worker.StartDate!.Value);
        audit.Record("worker.activated", nameof(Worker), worker.Id, $"Activated {worker.FullName}; start date {worker.StartDate:yyyy-MM-dd}");
        await notifier.NotifyWorkerAsync(worker.Id, "Onboarding complete", "Everything is in place for your start date. Welcome aboard.", "/me", ct);
        await db.SaveChangesAsync(ct);
    }
}

public sealed record AddRequirementCommand(Guid WorkerId, string? DocumentType);

public sealed record WaiveRequirementCommand(Guid RequirementId, string? Reason);

/// <summary>HR adjusts what a worker must provide: ask for an extra document, waive one that does not apply (a citizen needs no work permit), or restore it.</summary>
public sealed class ManageRequirements(IAppDb db, ICurrentUser currentUser, IAuditLog audit, INotifier notifier) : IUseCase
{
    public async Task<Guid> AddAsync(AddRequirementCommand command, CancellationToken ct)
    {
        currentUser.Require(Permissions.ComplianceManage);
        var worker = await PeopleAccess.WorkerAsync(db, command.WorkerId, ct);
        new Validator().Must(DocumentTypes.IsKnown(command.DocumentType), "documentType", "Choose a document type.").ThrowIfInvalid();
        if (worker.Status == WorkerStatus.Ended)
        {
            throw new ConflictException("Documents cannot be requested from a worker whose engagement has ended.");
        }

        if (await db.Set<DocumentRequirement>().AnyAsync(r => r.WorkerId == worker.Id && r.DocumentType == command.DocumentType, ct))
        {
            throw new ConflictException($"{DocumentTypes.Label(command.DocumentType!)} is already on {worker.FullName}'s list.");
        }

        var requirement = DocumentRequirement.Create(worker.OrganizationId, worker.Id, command.DocumentType!);
        db.Set<DocumentRequirement>().Add(requirement);
        audit.Record("document.requested", nameof(Worker), worker.Id, $"Requested {DocumentTypes.Label(requirement.DocumentType).ToLowerInvariant()} from {worker.FullName}");
        await notifier.NotifyWorkerAsync(worker.Id, "A document is needed", $"Please upload: {DocumentTypes.Label(requirement.DocumentType)}.", "/me/profile?tab=documents", ct);
        await db.SaveChangesAsync(ct);
        return requirement.Id;
    }

    public async Task WaiveAsync(WaiveRequirementCommand command, CancellationToken ct)
    {
        currentUser.Require(Permissions.ComplianceManage);
        var requirement = await db.Set<DocumentRequirement>().FirstOrDefaultAsync(r => r.Id == command.RequirementId, ct) ?? throw new NotFoundException("Document requirement");
        new Validator().Required(command.Reason, "reason", "Reason", 300).ThrowIfInvalid();
        if (requirement.PendingDocumentId is { } pendingId && await db.Set<WorkerDocument>().FirstOrDefaultAsync(d => d.Id == pendingId, ct) is { } pending)
        {
            pending.Supersede();
        }

        requirement.Waive(command.Reason!);
        audit.Record("document.waived", nameof(Worker), requirement.WorkerId, $"Waived {DocumentTypes.Label(requirement.DocumentType).ToLowerInvariant()}: {command.Reason!.Trim()}");
        await db.SaveChangesAsync(ct);
    }

    public async Task RestoreAsync(Guid requirementId, CancellationToken ct)
    {
        currentUser.Require(Permissions.ComplianceManage);
        var requirement = await db.Set<DocumentRequirement>().FirstOrDefaultAsync(r => r.Id == requirementId, ct) ?? throw new NotFoundException("Document requirement");
        requirement.Unwaive();
        audit.Record("document.waiver_removed", nameof(Worker), requirement.WorkerId, $"Required again: {DocumentTypes.Label(requirement.DocumentType).ToLowerInvariant()}");
        await db.SaveChangesAsync(ct);
    }
}
