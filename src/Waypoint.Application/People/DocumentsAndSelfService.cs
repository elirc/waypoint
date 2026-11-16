using Microsoft.EntityFrameworkCore;
using Waypoint.Application.Abstractions;
using Waypoint.Application.Common;
using Waypoint.Domain.Common;
using Waypoint.Domain.Identity;
using Waypoint.Domain.People;
using Waypoint.Domain.Workforce;

namespace Waypoint.Application.People;

public sealed record UploadDocumentCommand(Guid RequirementId, Stream Content, string? FileName, string? ContentType, DateOnly? ExpiresOn);

/// <summary>
/// A worker uploads a document for one of their requirements (or HR does it on their behalf).
/// The file goes through <see cref="IFileStorage"/> with the worker as owner and <c>compliance.manage</c> as the
/// permission, so only the worker and compliance staff can ever download it from <c>/files/{id}</c>.
/// </summary>
public sealed class UploadWorkerDocument(IAppDb db, ICurrentUser currentUser, IFileStorage storage, IAuditLog audit, INotifier notifier, TimeProvider clock) : IUseCase
{
    private static readonly string[] AllowedTypes = ["application/pdf", "image/png", "image/jpeg"];

    public async Task<Guid> Handle(UploadDocumentCommand command, CancellationToken ct)
    {
        var requirement = await db.Set<DocumentRequirement>().FirstOrDefaultAsync(r => r.Id == command.RequirementId, ct);
        var isSelf = requirement is not null && currentUser.WorkerId == requirement.WorkerId;
        if (requirement is null || (!isSelf && !currentUser.Can(Permissions.ComplianceManage)))
        {
            // Not yours and you are not compliance staff: the requirement "does not exist".
            throw new NotFoundException("Document requirement");
        }

        var worker = await PeopleAccess.WorkerAsync(db, requirement.WorkerId, ct);
        var today = PeopleAccess.Today(clock);
        var label = DocumentTypes.Label(requirement.DocumentType);
        new Validator()
            .Must(!string.IsNullOrWhiteSpace(command.FileName), "file", "Choose a file to upload.")
            .Must(string.IsNullOrWhiteSpace(command.FileName) || AllowedTypes.Contains(command.ContentType, StringComparer.OrdinalIgnoreCase), "file", "Upload a PDF, PNG or JPEG file.")
            .Must(command.ExpiresOn is null || command.ExpiresOn > today, "expiresOn", "The expiry date must be in the future.")
            .Must(command.ExpiresOn is not null || !DocumentTypes.ExpiryRequired(requirement.DocumentType), "expiresOn", $"Enter the date the {label.ToLowerInvariant()} expires.")
            .ThrowIfInvalid();
        if (worker.Status == WorkerStatus.Ended)
        {
            throw new ConflictException("This engagement has ended; documents can no longer be uploaded.");
        }

        var now = clock.GetUtcNow();
        var file = await storage.SaveAsync(command.Content, command.FileName!, command.ContentType!, "worker_document", worker.Id, Permissions.ComplianceManage, ct);
        if (requirement.PendingDocumentId is { } previousId && await db.Set<WorkerDocument>().FirstOrDefaultAsync(d => d.Id == previousId, ct) is { } previous)
        {
            previous.Supersede();
        }

        var document = WorkerDocument.Create(requirement, file.Id, file.FileName, command.ExpiresOn, now, currentUser.DisplayName);
        db.Set<WorkerDocument>().Add(document);
        requirement.Submit(document.Id);
        audit.Record("document.uploaded", nameof(Worker), worker.Id, $"Uploaded {label.ToLowerInvariant()} for {worker.FullName}", new { requirement.DocumentType, documentId = document.Id });
        if (isSelf)
        {
            await notifier.NotifyPermissionAsync(Permissions.ComplianceManage, "Document to review", $"{worker.FullName} uploaded: {label}.", "/compliance?status=review", ct);
        }

        await db.SaveChangesAsync(ct);
        return document.Id;
    }
}

public sealed record ReviewDocumentCommand(Guid DocumentId, bool Approve, DateOnly? ExpiresOn, string? Reason);

public sealed class ReviewWorkerDocument(IAppDb db, ICurrentUser currentUser, IAuditLog audit, INotifier notifier, TimeProvider clock) : IUseCase
{
    public async Task Handle(ReviewDocumentCommand command, CancellationToken ct)
    {
        currentUser.Require(Permissions.ComplianceManage);
        var document = await db.Set<WorkerDocument>().FirstOrDefaultAsync(d => d.Id == command.DocumentId, ct) ?? throw new NotFoundException("Document");
        if (currentUser.WorkerId == document.WorkerId)
        {
            // Four-eyes: the person a document is about never approves it, even if they work in HR.
            throw new ForbiddenException("You cannot review your own documents. Ask a colleague.");
        }

        var requirement = await db.Set<DocumentRequirement>().FirstAsync(r => r.Id == document.RequirementId, ct);
        var worker = await PeopleAccess.WorkerAsync(db, document.WorkerId, ct);
        var label = DocumentTypes.Label(document.DocumentType);
        var now = clock.GetUtcNow();

        if (command.Approve)
        {
            var expiresOn = command.ExpiresOn ?? document.ExpiresOn;
            document.Approve(now, currentUser.DisplayName, expiresOn, PeopleAccess.Today(clock));
            if (requirement.ApprovedDocumentId is { } oldId && await db.Set<WorkerDocument>().FirstOrDefaultAsync(d => d.Id == oldId, ct) is { } old)
            {
                old.Supersede();
            }

            requirement.Approve(document.Id, expiresOn);
            audit.Record("document.approved", nameof(Worker), worker.Id, $"Approved {label.ToLowerInvariant()} for {worker.FullName}", new { documentId = document.Id, expiresOn });
            await notifier.NotifyWorkerAsync(worker.Id, "Document approved", $"Your {label.ToLowerInvariant()} was approved.", "/me/profile?tab=documents", ct);
        }
        else
        {
            new Validator().Required(command.Reason, "reason", "Reason", 500).ThrowIfInvalid();
            document.Reject(now, currentUser.DisplayName, command.Reason!);
            requirement.Reject(document.Id, command.Reason!);
            audit.Record("document.rejected", nameof(Worker), worker.Id, $"Rejected {label.ToLowerInvariant()} for {worker.FullName}", new { documentId = document.Id });
            await notifier.NotifyWorkerAsync(worker.Id, "Document needs attention", $"Your {label.ToLowerInvariant()} was not accepted: {command.Reason!.Trim()}", "/me/profile?tab=documents", ct);
        }

        await db.SaveChangesAsync(ct);
    }
}

public sealed record WorkerDocumentsDto(IReadOnlyList<RequirementDto> Requirements, IReadOnlyList<DocumentDto> History);

public sealed class GetWorkerDocuments(IAppDb db, ICurrentUser currentUser, TimeProvider clock) : IUseCase
{
    public async Task<WorkerDocumentsDto> Handle(Guid workerId, CancellationToken ct)
    {
        currentUser.Require(Permissions.WorkersRead);
        await PeopleAccess.VisibleWorkerAsync(db, currentUser, workerId, ct);
        return await DocumentsReader.BuildAsync(db, workerId, PeopleAccess.Today(clock), ct);
    }
}

internal static class DocumentsReader
{
    public static async Task<WorkerDocumentsDto> BuildAsync(IAppDb db, Guid workerId, DateOnly today, CancellationToken ct)
    {
        var requirements = await OnboardingReader.RequirementsAsync(db, [workerId], today, ct);
        var history = await db.Set<WorkerDocument>().AsNoTracking()
            .Where(d => d.WorkerId == workerId)
            .OrderByDescending(d => d.UploadedAt).ThenBy(d => d.Id)
            .Take(50)
            .ToListAsync(ct);
        return new WorkerDocumentsDto(requirements, history.Select(OnboardingReader.Map).ToList());
    }
}

/// <summary>
/// Port: reversible encryption for the few values that must be stored but must not be readable from a database
/// dump (bank account numbers). The adapter uses ASP.NET Core Data Protection.
/// </summary>
public interface ISensitiveDataProtector
{
    string Protect(string plaintext);

    /// <summary>Returns null when the value cannot be decrypted (for example, the key ring was lost).</summary>
    string? Unprotect(string ciphertext);
}

public sealed record OffboardingDto(Guid CaseId, OffboardingReason Reason, string? Detail, DateOnly NoticeGivenOn, DateOnly EndDate, bool NoticeWaived, OffboardingStatus Status, string StartedByName, IReadOnlyList<ChecklistItemDto> Items);

public sealed record MyProfileDto(
    Guid WorkerId, string FullName, string Email, WorkerType Type, WorkerStatus Status, string CountryCode, string JobTitle, string? Department,
    string? ManagerName, DateOnly? StartDate, DateOnly? EndDate, Money Compensation, PayBasis PayBasis,
    PersonalDetailsDto PersonalDetails, BankDetailsDto? BankDetails, OnboardingProgressDto Onboarding, IReadOnlyList<DocumentDto> DocumentHistory);

/// <summary>Self-service: everything the signed-in worker's own profile page shows. No permission — it needs a linked worker, and only ever reads that worker.</summary>
public sealed class GetMyProfile(IAppDb db, ICurrentUser currentUser, TimeProvider clock) : IUseCase
{
    public async Task<MyProfileDto> Handle(CancellationToken ct)
    {
        var workerId = currentUser.RequireWorkerId();
        var worker = await db.Set<Worker>().AsNoTracking().FirstOrDefaultAsync(w => w.Id == workerId, ct) ?? throw new NotFoundException("Worker");
        var today = PeopleAccess.Today(clock);
        var managerName = worker.ManagerWorkerId is { } managerId
            ? await db.Set<Worker>().Where(w => w.Id == managerId).Select(w => w.FirstName + " " + w.LastName).FirstOrDefaultAsync(ct)
            : null;
        var bank = await db.Set<BankDetails>().AsNoTracking().FirstOrDefaultAsync(b => b.WorkerId == workerId, ct);
        var progress = (await OnboardingReader.BuildAsync(db, [worker], today, ct))[workerId];
        var history = await db.Set<WorkerDocument>().AsNoTracking()
            .Where(d => d.WorkerId == workerId)
            .OrderByDescending(d => d.UploadedAt).ThenBy(d => d.Id)
            .Take(50)
            .ToListAsync(ct);

        return new MyProfileDto(
            worker.Id, worker.FullName, worker.Email, worker.Type, worker.Status, worker.CountryCode, worker.JobTitle, worker.Department,
            managerName, worker.StartDate, worker.EndDate, worker.Compensation, worker.PayBasis,
            PeopleMapping.Personal(worker), bank is null ? null : PeopleMapping.Bank(bank), progress, history.Select(OnboardingReader.Map).ToList());
    }
}

public sealed record UpdatePersonalDetailsCommand(string? Phone, DateOnly? DateOfBirth, string? Nationality, string? HomeAddress, string? EmergencyContactName, string? EmergencyContactPhone);

public sealed class UpdateMyPersonalDetails(IAppDb db, ICurrentUser currentUser, IAuditLog audit, TimeProvider clock) : IUseCase
{
    public async Task Handle(UpdatePersonalDetailsCommand command, CancellationToken ct)
    {
        var workerId = currentUser.RequireWorkerId();
        var worker = await PeopleAccess.WorkerAsync(db, workerId, ct);
        var today = PeopleAccess.Today(clock);
        new Validator()
            .Required(command.Phone, "phone", "Phone", 40)
            .Must(command.DateOfBirth is not null, "dateOfBirth", "Date of birth is required.")
            .Must(command.DateOfBirth is null || (command.DateOfBirth <= today.AddYears(-16) && command.DateOfBirth >= today.AddYears(-100)), "dateOfBirth", "Enter a valid date of birth (you must be at least 16).")
            .MaxLength(command.Nationality, "nationality", "Nationality", 80)
            .Required(command.HomeAddress, "homeAddress", "Home address", 500)
            .MaxLength(command.EmergencyContactName, "emergencyContactName", "Emergency contact name", 120)
            .MaxLength(command.EmergencyContactPhone, "emergencyContactPhone", "Emergency contact phone", 40)
            .ThrowIfInvalid();
        if (worker.Status == WorkerStatus.Ended)
        {
            throw new ConflictException("This engagement has ended; the record can no longer be changed.");
        }

        worker.UpdatePersonalDetails(command.Phone!, command.DateOfBirth!.Value, command.Nationality, command.HomeAddress!, command.EmergencyContactName, command.EmergencyContactPhone, today);
        await OnboardingSync.SetAsync(db, workerId, ChecklistKinds.PersonalDetails, true, clock.GetUtcNow(), worker.FullName, ct);
        // The audit entry says THAT details changed, never WHAT they are: audit rows are widely readable and kept for years.
        audit.Record("worker.personal_details_updated", nameof(Worker), workerId, $"{worker.FullName} updated their personal details");
        await db.SaveChangesAsync(ct);
    }
}

public sealed record SaveBankDetailsCommand(string? AccountHolderName, string? BankName, string? BankCountryCode, string? Currency, string? AccountNumber, string? RoutingCode);

/// <summary>
/// The worker enters where they are paid. Only the worker can write these (HR cannot type a bank account for someone
/// else — that is the classic payroll-diversion fraud). The number is encrypted before it reaches the entity.
/// </summary>
public sealed class SaveMyBankDetails(IAppDb db, ICurrentUser currentUser, ISensitiveDataProtector protector, IAuditLog audit, INotifier notifier, TimeProvider clock) : IUseCase
{
    public async Task Handle(SaveBankDetailsCommand command, CancellationToken ct)
    {
        var workerId = currentUser.RequireWorkerId();
        var worker = await PeopleAccess.WorkerAsync(db, workerId, ct);
        var account = BankAccountRules.Normalize(command.AccountNumber);
        var routing = BankAccountRules.Normalize(command.RoutingCode);
        var country = command.BankCountryCode?.Trim().ToUpperInvariant() ?? "";
        var validator = new Validator()
            .Required(command.AccountHolderName, "accountHolderName", "Account holder", 120)
            .Required(command.BankName, "bankName", "Bank name", 120)
            .Must(country.Length == 2 && country.All(char.IsAsciiLetterUpper), "bankCountryCode", "Choose the country of the bank.")
            .Must(Currencies.IsKnown(command.Currency), "currency", "Choose the account currency.")
            .Must(routing.Length <= 20 && routing.All(char.IsAsciiLetterOrDigit), "routingCode", "The routing code can have up to 20 letters and digits.");
        if (BankAccountRules.Problem(account) is { } problem)
        {
            validator.Add("accountNumber", problem);
        }

        validator.ThrowIfInvalid();
        if (worker.Status == WorkerStatus.Ended)
        {
            throw new ConflictException("This engagement has ended; the record can no longer be changed.");
        }

        var bank = await db.Set<BankDetails>().FirstOrDefaultAsync(b => b.WorkerId == workerId, ct);
        var isChange = bank is not null;
        if (bank is null)
        {
            bank = BankDetails.Create(worker.OrganizationId, workerId);
            db.Set<BankDetails>().Add(bank);
        }

        bank.Set(command.AccountHolderName!, command.BankName!, country, command.Currency!, protector.Protect(account), routing.Length == 0 ? null : protector.Protect(routing), BankAccountRules.Last4(account));
        await OnboardingSync.SetAsync(db, workerId, ChecklistKinds.BankDetails, true, clock.GetUtcNow(), worker.FullName, ct);
        audit.Record("worker.bank_details_updated", nameof(Worker), workerId, $"{worker.FullName} {(isChange ? "changed" : "added")} their bank details");
        if (isChange)
        {
            // A changed payout account is a fraud signal: tell the worker (was it you?) and the people who run payroll.
            await notifier.NotifyWorkerAsync(workerId, "Your bank details were changed", "If this was not you, contact your HR team immediately.", "/me/profile?tab=bank", ct);
            await notifier.NotifyPermissionAsync(Permissions.PayrollManage, "Bank details changed", $"{worker.FullName} changed the account they are paid into.", $"/people/{workerId}", ct);
        }

        await db.SaveChangesAsync(ct);
    }
}

public sealed record RevealedBankDetailsDto(string AccountHolderName, string BankName, string BankCountryCode, string Currency, string AccountNumber, string? RoutingCode);

/// <summary>
/// Shows the full account number to someone who runs payroll. Every reveal is audited (who, whose, when — not the number).
/// This is also the query a payout integration would call.
/// </summary>
public sealed class RevealBankDetails(IAppDb db, ICurrentUser currentUser, ISensitiveDataProtector protector, IAuditLog audit) : IUseCase
{
    public async Task<RevealedBankDetailsDto> Handle(Guid workerId, CancellationToken ct)
    {
        currentUser.Require(Permissions.PayrollManage);
        var worker = await PeopleAccess.WorkerAsync(db, workerId, ct);
        var bank = await db.Set<BankDetails>().AsNoTracking().FirstOrDefaultAsync(b => b.WorkerId == workerId, ct) ?? throw new NotFoundException("Bank details");
        var account = protector.Unprotect(bank.AccountNumberCipher)
            ?? throw new ConflictException("These bank details can no longer be decrypted. Ask the worker to enter them again.");
        var routing = bank.RoutingCodeCipher is null ? null : protector.Unprotect(bank.RoutingCodeCipher);
        audit.Record("worker.bank_details_revealed", nameof(Worker), workerId, $"Viewed {worker.FullName}'s full bank details");
        await db.SaveChangesAsync(ct);
        return new RevealedBankDetailsDto(bank.AccountHolderName, bank.BankName, bank.BankCountryCode, bank.Currency, account, routing);
    }
}
