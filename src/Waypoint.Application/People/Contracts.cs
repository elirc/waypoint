using Microsoft.EntityFrameworkCore;
using Waypoint.Application.Abstractions;
using Waypoint.Application.Common;
using Waypoint.Domain.Common;
using Waypoint.Domain.Countries;
using Waypoint.Domain.Identity;
using Waypoint.Domain.People;
using Waypoint.Domain.Workforce;

namespace Waypoint.Application.People;

/// <summary>Everything a contract template may print. Built by the application layer; the renderer does no lookups of its own.</summary>
public sealed record ContractDocumentData(
    ContractKind Kind, int VersionNumber, string ClientLegalName, string? ClientAddress,
    string WorkerFullName, string WorkerEmail, string CountryCode, string JobTitle,
    Money Compensation, PayBasis PayBasis, DateOnly? CompensationEffectiveFrom, DateOnly? StartDate, ContractTerms Terms);

public sealed record RenderedContract(string TemplateKey, string Body);

/// <summary>Port: turns hire data into the text of an agreement. The adapter lives in Infrastructure/People.</summary>
public interface IContractRenderer
{
    RenderedContract Render(ContractDocumentData data);
}

/// <summary>
/// Issues contract versions. Not a use case (it does not authorize or save): use cases call it inside their own
/// unit of work so "change the worker" and "issue the matching contract text" commit together or not at all.
/// </summary>
public sealed class ContractIssuer(IAppDb db, ICurrentUser currentUser, IContractRenderer renderer, INotifier notifier, TimeProvider clock) : IScoped
{
    /// <summary>Renders the contract's CURRENT version number from the worker's present data and adds it to the unit of work.</summary>
    /// <param name="compensationOverride">For a pay change that is recorded now but effective later: print the new amount and its date.</param>
    public async Task<ContractVersion> IssueVersionAsync(Contract contract, Worker worker, string changeSummary, (Money Amount, PayBasis Basis, DateOnly EffectiveFrom)? compensationOverride, CancellationToken ct)
    {
        var organizationId = worker.OrganizationId;
        var client = await db.Set<Organization>().Where(o => o.Id == organizationId).Select(o => new { o.LegalName, o.Address }).FirstAsync(ct);
        var rendered = renderer.Render(new ContractDocumentData(
            contract.Kind, contract.CurrentVersion, client.LegalName, client.Address,
            worker.FullName, worker.Email, worker.CountryCode, worker.JobTitle,
            compensationOverride?.Amount ?? worker.Compensation, compensationOverride?.Basis ?? worker.PayBasis, compensationOverride?.EffectiveFrom,
            worker.StartDate, contract.GetTerms()));
        var version = ContractVersion.Create(contract, contract.CurrentVersion, rendered.TemplateKey, rendered.Body, changeSummary, currentUser.IsAuthenticated ? currentUser.DisplayName : "system");
        db.Set<ContractVersion>().Add(version);
        return version;
    }

    /// <summary>
    /// If the worker has a live agreement, amends it (same terms, fresh text) because something printed in it changed.
    /// Returns the new version number, or null when there was nothing to amend.
    /// </summary>
    public async Task<int?> AmendForWorkerChangeAsync(Worker worker, string changeSummary, (Money Amount, PayBasis Basis, DateOnly EffectiveFrom)? compensationOverride, CancellationToken ct)
    {
        var contract = await db.Set<Contract>().FirstOrDefaultAsync(c => c.WorkerId == worker.Id, ct);
        if (contract is null || contract.Status == ContractStatus.Terminated)
        {
            return null;
        }

        var wasSent = contract.Status != ContractStatus.Draft;
        var version = contract.Amend(contract.GetTerms(), clock.GetUtcNow());
        await IssueVersionAsync(contract, worker, changeSummary, compensationOverride, ct);
        if (wasSent)
        {
            await ReopenSignTaskAsync(worker.Id, ct);
            await notifier.NotifyWorkerAsync(worker.Id, "Your agreement was updated", $"{changeSummary}. Please review and sign version {version}.", "/me/profile?tab=contract", ct);
        }

        return version;
    }

    /// <summary>An amendment un-signs the agreement, so an onboarding worker's "sign" task opens again.</summary>
    public async Task ReopenSignTaskAsync(Guid workerId, CancellationToken ct)
    {
        var item = await db.Set<ChecklistItem>().FirstOrDefaultAsync(i => i.WorkerId == workerId && i.Phase == ChecklistPhase.Onboarding && i.Kind == ChecklistKinds.SignContract, ct);
        item?.Reopen();
    }
}

public sealed record ContractListItemDto(Guid Id, Guid WorkerId, string WorkerName, string CountryCode, ContractKind Kind, ContractStatus Status, int CurrentVersion, int ActiveVersion, DateTimeOffset UpdatedAt);

public sealed record ContractFilter(ContractStatus? Status = null, string? Search = null);

public sealed class ListContracts(IAppDb db, ICurrentUser currentUser) : IUseCase
{
    public async Task<PagedResult<ContractListItemDto>> Handle(ContractFilter filter, PageRequest page, CancellationToken ct)
    {
        currentUser.Require(Permissions.ContractsManage);
        var query =
            from c in db.Set<Contract>()
            join w in db.Set<Worker>() on c.WorkerId equals w.Id
            select new { c, w };
        if (filter.Status is { } status)
        {
            query = query.Where(x => x.c.Status == status);
        }

        if (!string.IsNullOrWhiteSpace(filter.Search))
        {
            var term = filter.Search.Trim().ToLowerInvariant();
            query = query.Where(x => (x.w.FirstName + " " + x.w.LastName).ToLower().Contains(term) || x.w.Email.Contains(term));
        }

        return await query
            .OrderByDescending(x => x.c.UpdatedAt).ThenBy(x => x.c.Id)
            .Select(x => new ContractListItemDto(x.c.Id, x.w.Id, x.w.FirstName + " " + x.w.LastName, x.w.CountryCode, x.c.Kind, x.c.Status, x.c.CurrentVersion, x.c.ActiveVersion, x.c.UpdatedAt))
            .ToPagedAsync(page, ct);
    }
}

public sealed record ContractVersionDto(Guid Id, int VersionNumber, string TemplateKey, string ChangeSummary, string ContentHash, string CreatedByName, DateTimeOffset CreatedAt);

public sealed record ContractSignatureDto(int VersionNumber, SignerRole Role, string SignerName, DateTimeOffset SignedAt, string IpAddress, string ContentHash);

/// <param name="Body">The text of <see cref="ShownVersion"/>.</param>
public sealed record ContractDetailDto(
    Guid Id, Guid WorkerId, string WorkerName, string WorkerEmail, string CountryCode, string JobTitle, WorkerStatus WorkerStatus,
    ContractKind Kind, ContractStatus Status, int CurrentVersion, int ActiveVersion,
    int ProbationDays, int NoticePeriodDays, int PaidLeaveDays, string? ScopeOfWork,
    DateTimeOffset? SentAt, DateTimeOffset? WorkerSignedAt, DateTimeOffset? ActivatedAt, DateTimeOffset? TerminatedAt, string? TerminationReason,
    int ShownVersion, string Body, string ContentHash,
    IReadOnlyList<ContractVersionDto> Versions, IReadOnlyList<ContractSignatureDto> Signatures);

internal static class ContractReader
{
    public static async Task<ContractDetailDto> BuildAsync(IAppDb db, Contract contract, int? versionNumber, CancellationToken ct)
    {
        var worker = await db.Set<Worker>().AsNoTracking().FirstAsync(w => w.Id == contract.WorkerId, ct);
        var versions = await db.Set<ContractVersion>().AsNoTracking()
            .Where(v => v.ContractId == contract.Id)
            .OrderByDescending(v => v.VersionNumber)
            .Take(100)
            .ToListAsync(ct);
        var shown = versions.FirstOrDefault(v => v.VersionNumber == (versionNumber ?? contract.CurrentVersion)) ?? throw new NotFoundException("Contract version");
        var signatures = await db.Set<ContractSignature>().AsNoTracking()
            .Where(s => s.ContractId == contract.Id)
            .OrderByDescending(s => s.SignedAt).ThenBy(s => s.Id)
            .Take(200)
            .Select(s => new ContractSignatureDto(s.VersionNumber, s.Role, s.SignerName, s.SignedAt, s.IpAddress, s.ContentHash))
            .ToListAsync(ct);

        return new ContractDetailDto(
            contract.Id, worker.Id, worker.FullName, worker.Email, worker.CountryCode, worker.JobTitle, worker.Status,
            contract.Kind, contract.Status, contract.CurrentVersion, contract.ActiveVersion,
            contract.ProbationDays, contract.NoticePeriodDays, contract.PaidLeaveDays, contract.ScopeOfWork,
            contract.SentAt, contract.WorkerSignedAt, contract.ActivatedAt, contract.TerminatedAt, contract.TerminationReason,
            shown.VersionNumber, shown.Body, shown.ContentHash,
            versions.Select(v => new ContractVersionDto(v.Id, v.VersionNumber, v.TemplateKey, v.ChangeSummary, v.ContentHash, v.CreatedByName, v.CreatedAt)).ToList(),
            signatures);
    }

    public static async Task<ContractVersion> CurrentVersionAsync(IAppDb db, Contract contract, CancellationToken ct) =>
        await db.Set<ContractVersion>().FirstAsync(v => v.ContractId == contract.Id && v.VersionNumber == contract.CurrentVersion, ct);
}

public sealed class GetContract(IAppDb db, ICurrentUser currentUser) : IUseCase
{
    /// <param name="versionNumber">Which version's text to return; null = the current one.</param>
    public async Task<ContractDetailDto> Handle(Guid contractId, int? versionNumber, CancellationToken ct)
    {
        currentUser.Require(Permissions.ContractsManage);
        var contract = await db.Set<Contract>().AsNoTracking().FirstOrDefaultAsync(c => c.Id == contractId, ct) ?? throw new NotFoundException("Contract");
        return await ContractReader.BuildAsync(db, contract, versionNumber, ct);
    }
}

/// <summary>Self-service: the caller's own agreement. Drafts are invisible to the worker — a draft is the company still thinking.</summary>
public sealed class GetMyContract(IAppDb db, ICurrentUser currentUser) : IUseCase
{
    public async Task<ContractDetailDto?> Handle(CancellationToken ct)
    {
        var workerId = currentUser.RequireWorkerId();
        var contract = await db.Set<Contract>().AsNoTracking().FirstOrDefaultAsync(c => c.WorkerId == workerId && c.Status != ContractStatus.Draft, ct);
        return contract is null ? null : await ContractReader.BuildAsync(db, contract, null, ct);
    }
}

public sealed class SendContract(IAppDb db, ICurrentUser currentUser, IAuditLog audit, INotifier notifier, TimeProvider clock) : IUseCase
{
    public async Task Handle(Guid contractId, CancellationToken ct)
    {
        currentUser.Require(Permissions.ContractsManage);
        var contract = await db.Set<Contract>().FirstOrDefaultAsync(c => c.Id == contractId, ct) ?? throw new NotFoundException("Contract");
        var worker = await PeopleAccess.WorkerAsync(db, contract.WorkerId, ct);
        contract.Send(clock.GetUtcNow());
        audit.Record("contract.sent", nameof(Worker), worker.Id, $"Sent agreement v{contract.CurrentVersion} to {worker.FullName} for signature", new { contractId, version = contract.CurrentVersion });
        await notifier.NotifyWorkerAsync(worker.Id, "Your agreement is ready to sign", "Read it carefully, then sign with your full name.", "/me/profile?tab=contract", ct);
        await db.SaveChangesAsync(ct);
    }
}

/// <param name="ContentHash">The hash of the text the signer was shown (a hidden form field). Proves they are signing the current version.</param>
public sealed record SignContractCommand(Guid ContractId, string? TypedName, string? ContentHash, bool Agreed, string? IpAddress, string? UserAgent);

/// <summary>
/// The worker signs their own agreement. "E-signature" here = intent (a ticked statement + their typed legal name)
/// + identity (their authenticated login) + integrity (the SHA-256 of the exact text) + context (time, IP, browser).
/// </summary>
public sealed class SignContract(IAppDb db, ICurrentUser currentUser, IAuditLog audit, INotifier notifier, TimeProvider clock) : IUseCase
{
    public async Task Handle(SignContractCommand command, CancellationToken ct)
    {
        var workerId = currentUser.RequireWorkerId();
        var userId = currentUser.RequireUserId();
        // Filtering on WorkerId is the authorization: somebody else's contract id behaves exactly like a missing one.
        var contract = await db.Set<Contract>().FirstOrDefaultAsync(c => c.Id == command.ContractId && c.WorkerId == workerId, ct) ?? throw new NotFoundException("Contract");
        var worker = await PeopleAccess.WorkerAsync(db, workerId, ct);

        new Validator()
            .Must(command.Agreed, "agreed", "Tick the box to confirm you have read and agree to the agreement.")
            .Must(ContractSignature.NameMatches(command.TypedName, worker.FullName), "typedName", $"Type your full name exactly as it appears in the agreement: {worker.FullName}.")
            .ThrowIfInvalid();

        var now = clock.GetUtcNow();
        var version = await ContractReader.CurrentVersionAsync(db, contract, ct);
        contract.RecordWorkerSignature(now);
        db.Set<ContractSignature>().Add(ContractSignature.Create(version, SignerRole.Worker, userId, command.TypedName!.Trim(), now, command.IpAddress, command.UserAgent, command.ContentHash));

        await OnboardingSync.SetAsync(db, workerId, ChecklistKinds.SignContract, true, now, worker.FullName, ct);
        audit.Record("contract.signed", nameof(Worker), workerId, $"{worker.FullName} signed agreement v{version.VersionNumber}", new { contractId = contract.Id, version = version.VersionNumber, hash = version.ContentHash });
        await notifier.NotifyPermissionAsync(Permissions.ContractsManage, "Agreement signed", $"{worker.FullName} signed their agreement. Countersign to make it active.", $"/contracts/{contract.Id}", ct);
        await db.SaveChangesAsync(ct);
    }
}

public sealed record CountersignContractCommand(Guid ContractId, string? TypedName, string? ContentHash, string? IpAddress, string? UserAgent);

public sealed class CountersignContract(IAppDb db, ICurrentUser currentUser, IAuditLog audit, INotifier notifier, TimeProvider clock) : IUseCase
{
    public async Task Handle(CountersignContractCommand command, CancellationToken ct)
    {
        currentUser.Require(Permissions.ContractsManage);
        // A signature needs a person: an API key can send and amend, but it cannot sign.
        var userId = currentUser.RequireUserId();
        var contract = await db.Set<Contract>().FirstOrDefaultAsync(c => c.Id == command.ContractId, ct) ?? throw new NotFoundException("Contract");
        var worker = await PeopleAccess.WorkerAsync(db, contract.WorkerId, ct);

        new Validator()
            .Must(ContractSignature.NameMatches(command.TypedName, currentUser.DisplayName), "typedName", $"Type your full name to sign: {currentUser.DisplayName}.")
            .ThrowIfInvalid();

        var now = clock.GetUtcNow();
        var version = await ContractReader.CurrentVersionAsync(db, contract, ct);
        contract.Countersign(now);
        db.Set<ContractSignature>().Add(ContractSignature.Create(version, SignerRole.Company, userId, command.TypedName!.Trim(), now, command.IpAddress, command.UserAgent, command.ContentHash));
        audit.Record("contract.countersigned", nameof(Worker), worker.Id, $"Countersigned agreement v{version.VersionNumber}; it is now active", new { contractId = contract.Id, version = version.VersionNumber, hash = version.ContentHash });
        await notifier.NotifyWorkerAsync(worker.Id, "Your agreement is fully signed", $"Version {version.VersionNumber} is now in force. You can read it any time under Profile & contract.", "/me/profile?tab=contract", ct);
        await db.SaveChangesAsync(ct);
    }
}

public sealed record AmendContractCommand(Guid ContractId, string? JobTitle, int? ProbationDays, int? NoticePeriodDays, int? PaidLeaveDays, string? ScopeOfWork, string? ChangeSummary);

/// <summary>
/// Changes the agreement's terms or the job title. Always creates a NEW version; if the agreement had been sent,
/// it goes back to the worker for signature and the previously signed version stays in force until they sign.
/// </summary>
public sealed class AmendContract(IAppDb db, ICurrentUser currentUser, IAuditLog audit, INotifier notifier, ContractIssuer issuer, TimeProvider clock) : IUseCase
{
    public async Task<int> Handle(AmendContractCommand command, CancellationToken ct)
    {
        currentUser.Require(Permissions.ContractsManage);
        var contract = await db.Set<Contract>().FirstOrDefaultAsync(c => c.Id == command.ContractId, ct) ?? throw new NotFoundException("Contract");
        var worker = await PeopleAccess.WorkerAsync(db, contract.WorkerId, ct);

        var terms = new ContractTerms(
            command.ProbationDays ?? contract.ProbationDays,
            command.NoticePeriodDays ?? contract.NoticePeriodDays,
            command.PaidLeaveDays ?? contract.PaidLeaveDays,
            contract.Kind == ContractKind.Contractor ? command.ScopeOfWork ?? contract.ScopeOfWork : null);
        var validator = new Validator()
            .Required(command.ChangeSummary, "changeSummary", "Summary of the change", 300)
            .Required(command.JobTitle ?? worker.JobTitle, "jobTitle", "Job title", 120);
        HireRules.ValidateTerms(validator, worker.Type, worker.CountryCode, terms);
        validator.ThrowIfInvalid();

        var jobTitle = (command.JobTitle ?? worker.JobTitle).Trim();
        if (terms == contract.GetTerms() && jobTitle == worker.JobTitle)
        {
            throw new ConflictException("Nothing changed: edit the job title or at least one term to issue an amendment.");
        }

        if (jobTitle != worker.JobTitle)
        {
            worker.UpdateProfile(worker.FirstName, worker.LastName, worker.Email, jobTitle, worker.Department, worker.ManagerWorkerId);
        }

        var wasSent = contract.Status != ContractStatus.Draft;
        var version = contract.Amend(terms, clock.GetUtcNow());
        await issuer.IssueVersionAsync(contract, worker, command.ChangeSummary!.Trim(), null, ct);
        if (wasSent)
        {
            await issuer.ReopenSignTaskAsync(worker.Id, ct);
            await notifier.NotifyWorkerAsync(worker.Id, "Your agreement was updated", $"{command.ChangeSummary.Trim()}. Please review and sign version {version}.", "/me/profile?tab=contract", ct);
        }

        audit.Record("contract.amended", nameof(Worker), worker.Id, $"Issued agreement v{version}: {command.ChangeSummary.Trim()}", new { contractId = contract.Id, version });
        await db.SaveChangesAsync(ct);
        return version;
    }
}

public sealed record TerminateContractCommand(Guid ContractId, string? Reason);

/// <summary>
/// Withdraws an agreement before the engagement starts, or closes one after it ended. For someone who is working,
/// the way to end the agreement is offboarding — which terminates it on the end date — so that is refused here.
/// </summary>
public sealed class TerminateContract(IAppDb db, ICurrentUser currentUser, IAuditLog audit, INotifier notifier, TimeProvider clock) : IUseCase
{
    public async Task Handle(TerminateContractCommand command, CancellationToken ct)
    {
        currentUser.Require(Permissions.ContractsManage);
        var contract = await db.Set<Contract>().FirstOrDefaultAsync(c => c.Id == command.ContractId, ct) ?? throw new NotFoundException("Contract");
        var worker = await PeopleAccess.WorkerAsync(db, contract.WorkerId, ct);
        new Validator().Required(command.Reason, "reason", "Reason", 500).ThrowIfInvalid();
        if (worker.Status is WorkerStatus.Active or WorkerStatus.Offboarding)
        {
            throw new ConflictException($"{worker.FullName} is currently engaged. Start offboarding from their profile; the agreement terminates on the last working day.");
        }

        contract.Terminate(clock.GetUtcNow(), command.Reason!);
        audit.Record("contract.terminated", nameof(Worker), worker.Id, $"Terminated the agreement with {worker.FullName}", new { contractId = contract.Id });
        await notifier.NotifyWorkerAsync(worker.Id, "Your agreement was withdrawn", "Contact your HR team if you have questions.", "/me/profile?tab=contract", ct);
        await db.SaveChangesAsync(ct);
    }
}
