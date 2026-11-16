using Waypoint.Domain.Common;
using Waypoint.Domain.Countries;

namespace Waypoint.Domain.People;

public enum ChecklistPhase
{
    Onboarding,
    Offboarding,
}

public enum ChecklistStatus
{
    Open,
    Done,
}

/// <summary>The stable codes of checklist items. Strings (not an enum) so a new kind never needs a data migration.</summary>
public static class ChecklistKinds
{
    public const string PersonalDetails = "personal_details";
    public const string BankDetails = "bank_details";
    public const string SignContract = "sign_contract";

    public const string FinalPay = "final_pay";
    public const string AssetReturn = "asset_return";
    public const string AccessRevocation = "access_revocation";
    public const string Handover = "handover";

    /// <summary>The standard onboarding tasks, in display order. Document uploads are tracked separately as <see cref="DocumentRequirement"/>s.</summary>
    public static readonly IReadOnlyList<(string Kind, string Title)> Onboarding =
    [
        (PersonalDetails, "Complete personal details"),
        (BankDetails, "Add bank details"),
        (SignContract, "Sign the agreement"),
    ];

    public static readonly IReadOnlyList<(string Kind, string Title, bool Required)> Offboarding =
    [
        (FinalPay, "Confirm final pay with payroll", true),
        (AssetReturn, "Collect company equipment", true),
        (AccessRevocation, "Revoke system access", true),
        (Handover, "Agree a knowledge handover", false),
    ];
}

/// <summary>
/// One line of a worker's onboarding or offboarding checklist. Onboarding items are "system tracked": use cases tick
/// them when the underlying fact becomes true (details saved, agreement signed). Offboarding items are ticked by a person.
/// </summary>
public sealed class ChecklistItem : TenantEntity
{
    private ChecklistItem()
    {
    }

    public Guid WorkerId { get; private set; }

    public ChecklistPhase Phase { get; private set; }

    /// <summary>The offboarding case this item belongs to (a worker can be offboarded, kept, and offboarded again).</summary>
    public Guid? CaseId { get; private set; }

    public string Kind { get; private set; } = "";

    public string Title { get; private set; } = "";

    public bool IsRequired { get; private set; }

    public bool IsSystemTracked { get; private set; }

    public ChecklistStatus Status { get; private set; }

    public DateTimeOffset? CompletedAt { get; private set; }

    public string? CompletedByName { get; private set; }

    public int SortOrder { get; private set; }

    public static ChecklistItem Create(Guid organizationId, Guid workerId, ChecklistPhase phase, Guid? caseId, string kind, string title, bool isRequired, bool isSystemTracked, int sortOrder) => new()
    {
        OrganizationId = organizationId,
        WorkerId = workerId,
        Phase = phase,
        CaseId = caseId,
        Kind = Guard.NotBlank(kind, "Kind", 40),
        Title = Guard.NotBlank(title, "Title", 160),
        IsRequired = isRequired,
        IsSystemTracked = isSystemTracked,
        Status = ChecklistStatus.Open,
        SortOrder = sortOrder,
    };

    /// <summary>Idempotent, so "the worker saved their details again" does not move the completion time.</summary>
    public void Complete(DateTimeOffset now, string byName)
    {
        if (Status == ChecklistStatus.Done)
        {
            return;
        }

        Status = ChecklistStatus.Done;
        CompletedAt = now;
        CompletedByName = byName.Length > 160 ? byName[..160] : byName;
    }

    public void Reopen()
    {
        Status = ChecklistStatus.Open;
        CompletedAt = null;
        CompletedByName = null;
    }
}

/// <summary>Document types the platform knows how to ask for. The country catalogue refers to these codes.</summary>
public static class DocumentTypes
{
    public const string GovernmentId = "government_id";
    public const string TaxId = "tax_id";
    public const string ProofOfAddress = "proof_of_address";
    public const string WorkAuthorization = "work_authorization";
    public const string EducationCertificate = "education_certificate";
    public const string BackgroundCheckConsent = "background_check_consent";

    /// <summary>Listed in <see cref="CountryProfile.RequiredDocuments"/> but not an upload: it is the bank details form.</summary>
    public const string BankDetails = "bank_details";

    private static readonly Dictionary<string, (string Label, bool ExpiryRequired, string Help)> Known = new(StringComparer.Ordinal)
    {
        [GovernmentId] = ("Government-issued ID", false, "Passport or national identity card. Add the expiry date printed on it."),
        [TaxId] = ("Tax identification", false, "A document showing the worker's tax number in the country of work."),
        [ProofOfAddress] = ("Proof of address", false, "A utility bill or bank statement from the last three months."),
        [WorkAuthorization] = ("Work authorization", true, "Visa, residence permit or other proof of the right to work. Citizens can ask HR to waive this."),
        [EducationCertificate] = ("Education certificate", false, "Degree or professional certificate, when the role requires one."),
        [BackgroundCheckConsent] = ("Background check consent", false, "Signed consent form for a pre-employment check."),
    };

    public static IReadOnlyCollection<string> All => Known.Keys;

    public static bool IsKnown(string? code) => code is not null && Known.ContainsKey(code);

    public static string Label(string code) => Known.TryGetValue(code, out var known) ? known.Label : code.Replace('_', ' ');

    public static string Help(string code) => Known.TryGetValue(code, out var known) ? known.Help : "";

    /// <summary>Documents that are only valid until a date: HR cannot approve one without entering that date.</summary>
    public static bool ExpiryRequired(string code) => Known.TryGetValue(code, out var known) && known.ExpiryRequired;

    /// <summary>The uploads a country requires (the catalogue's list minus the bank details form). Unknown countries get a safe minimum.</summary>
    public static IReadOnlyList<string> RequiredFor(CountryProfile? country) =>
        (country?.RequiredDocuments ?? [GovernmentId, TaxId]).Where(code => code != BankDetails && IsKnown(code)).ToList();
}

public enum RequirementReview
{
    /// <summary>Nothing is waiting for a decision.</summary>
    None,
    PendingReview,
    Rejected,
}

/// <summary>What the compliance view shows for one requirement on one day. Derived — never stored — because it depends on today's date.</summary>
public enum ComplianceStatus
{
    Missing,
    PendingReview,
    Rejected,
    Valid,
    ExpiringSoon,
    Expired,
    Waived,
}

/// <summary>
/// "This worker must have a valid document of this type." One row per worker and type, created when onboarding
/// starts and kept for the whole engagement — so the onboarding checklist and the compliance view read the same rows.
/// It stores facts (which document is approved, until when, what is in review); the status is derived from them and a date.
/// </summary>
public sealed class DocumentRequirement : TenantEntity
{
    public const int ExpiryWarningDays = 60;

    private DocumentRequirement()
    {
    }

    public Guid WorkerId { get; private set; }

    public string DocumentType { get; private set; } = "";

    public bool IsWaived { get; private set; }

    public string? WaivedReason { get; private set; }

    /// <summary>The most recently approved document. Stays in place while a replacement is in review.</summary>
    public Guid? ApprovedDocumentId { get; private set; }

    /// <summary>Expiry of the approved document; null means it does not expire.</summary>
    public DateOnly? ExpiresOn { get; private set; }

    public RequirementReview Review { get; private set; }

    public Guid? PendingDocumentId { get; private set; }

    public string? LastRejectionReason { get; private set; }

    public static DocumentRequirement Create(Guid organizationId, Guid workerId, string documentType)
    {
        Guard.Against(!DocumentTypes.IsKnown(documentType), "unknown_document_type", $"Unknown document type '{documentType}'.");
        return new DocumentRequirement { OrganizationId = organizationId, WorkerId = workerId, DocumentType = documentType };
    }

    public void Submit(Guid documentId)
    {
        Guard.Against(IsWaived, "requirement_waived", "This document was waived; nothing needs to be uploaded.");
        Review = RequirementReview.PendingReview;
        PendingDocumentId = documentId;
        LastRejectionReason = null;
    }

    public void Approve(Guid documentId, DateOnly? expiresOn)
    {
        Guard.Against(PendingDocumentId != documentId, "not_pending", "Only the document currently in review can be approved.");
        ApprovedDocumentId = documentId;
        ExpiresOn = expiresOn;
        Review = RequirementReview.None;
        PendingDocumentId = null;
        LastRejectionReason = null;
    }

    public void Reject(Guid documentId, string reason)
    {
        Guard.Against(PendingDocumentId != documentId, "not_pending", "Only the document currently in review can be rejected.");
        Review = RequirementReview.Rejected;
        PendingDocumentId = null;
        LastRejectionReason = Guard.NotBlank(reason, "Reason", 500);
    }

    public void Waive(string reason)
    {
        IsWaived = true;
        WaivedReason = Guard.NotBlank(reason, "Reason", 300);
        Review = RequirementReview.None;
        PendingDocumentId = null;
    }

    public void Unwaive()
    {
        IsWaived = false;
        WaivedReason = null;
    }

    public ComplianceStatus Evaluate(DateOnly today)
    {
        if (IsWaived)
        {
            return ComplianceStatus.Waived;
        }

        var hasApproved = ApprovedDocumentId is not null;
        var expired = hasApproved && ExpiresOn is { } expires && expires < today;
        if (hasApproved && !expired)
        {
            // A still-valid document wins over whatever is happening to its replacement.
            return ExpiresOn is { } date && date <= today.AddDays(ExpiryWarningDays) ? ComplianceStatus.ExpiringSoon : ComplianceStatus.Valid;
        }

        return Review switch
        {
            RequirementReview.PendingReview => ComplianceStatus.PendingReview,
            RequirementReview.Rejected => ComplianceStatus.Rejected,
            _ => expired ? ComplianceStatus.Expired : ComplianceStatus.Missing,
        };
    }

    /// <summary>Good enough to start (or keep) working: waived, or an approved document that has not expired.</summary>
    public bool IsSatisfied(DateOnly today) => Evaluate(today) is ComplianceStatus.Waived or ComplianceStatus.Valid or ComplianceStatus.ExpiringSoon;
}

public enum DocumentStatus
{
    PendingReview,
    Approved,
    Rejected,
    /// <summary>Replaced by a newer upload before it was reviewed, or by a newer approved document.</summary>
    Superseded,
}

/// <summary>One uploaded file for one requirement, with its review decision. The bytes live in file storage.</summary>
public sealed class WorkerDocument : TenantEntity
{
    /// <summary>Days before expiry at which a reminder goes out; stage 4 is "expired".</summary>
    public static readonly IReadOnlyList<int> NoticeDays = [60, 30, 7];

    private WorkerDocument()
    {
    }

    public Guid WorkerId { get; private set; }

    public Guid RequirementId { get; private set; }

    public string DocumentType { get; private set; } = "";

    public Guid FileId { get; private set; }

    public string FileName { get; private set; } = "";

    public DocumentStatus Status { get; private set; }

    /// <summary>As claimed by the uploader, then confirmed (or corrected) by the reviewer.</summary>
    public DateOnly? ExpiresOn { get; private set; }

    public DateTimeOffset UploadedAt { get; private set; }

    public string UploadedByName { get; private set; } = "";

    public DateTimeOffset? ReviewedAt { get; private set; }

    public string? ReviewedByName { get; private set; }

    public string? RejectionReason { get; private set; }

    /// <summary>The highest expiry reminder already sent (0 = none, 1 = 60 days, 2 = 30 days, 3 = 7 days, 4 = expired). Makes the daily sweep idempotent.</summary>
    public int ExpiryNoticeStage { get; private set; }

    public static WorkerDocument Create(DocumentRequirement requirement, Guid fileId, string fileName, DateOnly? expiresOn, DateTimeOffset now, string uploadedByName) => new()
    {
        OrganizationId = requirement.OrganizationId,
        WorkerId = requirement.WorkerId,
        RequirementId = requirement.Id,
        DocumentType = requirement.DocumentType,
        FileId = fileId,
        FileName = fileName.Length > 255 ? fileName[..255] : fileName,
        Status = DocumentStatus.PendingReview,
        ExpiresOn = expiresOn,
        UploadedAt = now,
        UploadedByName = uploadedByName.Length > 160 ? uploadedByName[..160] : uploadedByName,
    };

    public void Approve(DateTimeOffset now, string byName, DateOnly? expiresOn, DateOnly today)
    {
        Guard.Against(Status != DocumentStatus.PendingReview, "invalid_transition", $"This document is already {Status.ToString().ToLowerInvariant()}.");
        Guard.Against(DocumentTypes.ExpiryRequired(DocumentType) && expiresOn is null, "expiry_required", $"Enter the expiry date of the {DocumentTypes.Label(DocumentType).ToLowerInvariant()}.");
        Guard.Against(expiresOn is { } date && date < today, "already_expired", "This document has already expired; ask for a current one.");
        Status = DocumentStatus.Approved;
        ExpiresOn = expiresOn;
        ReviewedAt = now;
        ReviewedByName = byName.Length > 160 ? byName[..160] : byName;
    }

    public void Reject(DateTimeOffset now, string byName, string reason)
    {
        Guard.Against(Status != DocumentStatus.PendingReview, "invalid_transition", $"This document is already {Status.ToString().ToLowerInvariant()}.");
        Status = DocumentStatus.Rejected;
        RejectionReason = Guard.NotBlank(reason, "Reason", 500);
        ReviewedAt = now;
        ReviewedByName = byName.Length > 160 ? byName[..160] : byName;
    }

    public void Supersede()
    {
        if (Status is DocumentStatus.PendingReview or DocumentStatus.Approved)
        {
            Status = DocumentStatus.Superseded;
        }
    }

    /// <summary>Which reminder is due on <paramref name="today"/>: 0 = none yet … 4 = expired.</summary>
    public int NoticeStageDue(DateOnly today)
    {
        if (Status != DocumentStatus.Approved || ExpiresOn is not { } expires)
        {
            return 0;
        }

        var daysLeft = expires.DayNumber - today.DayNumber;
        return daysLeft < 0 ? 4 : daysLeft <= NoticeDays[2] ? 3 : daysLeft <= NoticeDays[1] ? 2 : daysLeft <= NoticeDays[0] ? 1 : 0;
    }

    public void MarkNotified(int stage) => ExpiryNoticeStage = Math.Max(ExpiryNoticeStage, stage);
}

/// <summary>
/// Where a worker is paid. The account number and routing code are stored ENCRYPTED (the application layer
/// encrypts before calling <see cref="Set"/>); only the last four characters are kept in the clear, for display.
/// </summary>
public sealed class BankDetails : TenantEntity
{
    private BankDetails()
    {
    }

    public Guid WorkerId { get; private set; }

    public string AccountHolderName { get; private set; } = "";

    public string BankName { get; private set; } = "";

    public string BankCountryCode { get; private set; } = "";

    public string Currency { get; private set; } = "";

    public string AccountNumberCipher { get; private set; } = "";

    public string? RoutingCodeCipher { get; private set; }

    public string AccountLast4 { get; private set; } = "";

    public static BankDetails Create(Guid organizationId, Guid workerId) => new() { OrganizationId = organizationId, WorkerId = workerId };

    public void Set(string accountHolderName, string bankName, string bankCountryCode, string currency, string accountNumberCipher, string? routingCodeCipher, string accountLast4)
    {
        AccountHolderName = Guard.NotBlank(accountHolderName, "Account holder", 120);
        BankName = Guard.NotBlank(bankName, "Bank name", 120);
        var country = Guard.NotBlank(bankCountryCode, "Bank country", 2).ToUpperInvariant();
        Guard.Against(country.Length != 2, "invalid_country", "Bank country must be a two-letter ISO code.");
        BankCountryCode = country;
        Currency = Currencies.Normalize(currency);
        AccountNumberCipher = Guard.NotBlank(accountNumberCipher, "Account number", 2000);
        RoutingCodeCipher = string.IsNullOrWhiteSpace(routingCodeCipher) ? null : routingCodeCipher;
        AccountLast4 = Guard.NotBlank(accountLast4, "Account ending", 4);
    }

    public string Masked() => BankAccountRules.Mask(AccountLast4);
}

/// <summary>Format rules for account identifiers. Pure, so the IBAN checksum is unit-tested without a database.</summary>
public static class BankAccountRules
{
    /// <summary>Strips spaces and dashes and upper-cases: "de89 3704-0044" → "DE8937040044".</summary>
    public static string Normalize(string? value) =>
        new string((value ?? "").Where(c => !char.IsWhiteSpace(c) && c != '-').ToArray()).ToUpperInvariant();

    /// <summary>Null when acceptable, otherwise the message to show. Expects a normalized value.</summary>
    public static string? Problem(string normalized)
    {
        if (normalized.Length is < 5 or > 34 || !normalized.All(c => c is (>= '0' and <= '9') or (>= 'A' and <= 'Z')))
        {
            return "Enter the account number or IBAN using 5 to 34 letters and digits.";
        }

        return LooksLikeIban(normalized) && !IbanChecksumOk(normalized) ? "This IBAN has a typo: its check digits do not match." : null;
    }

    public static string Last4(string normalized) => normalized.Length <= 4 ? normalized : normalized[^4..];

    public static string Mask(string last4) => $"•••• {last4}";

    /// <summary>Two letters, two digits, then at least 11 more characters — the shape of every IBAN.</summary>
    public static bool LooksLikeIban(string normalized) =>
        normalized.Length >= 15 && char.IsAsciiLetterUpper(normalized[0]) && char.IsAsciiLetterUpper(normalized[1]) && char.IsAsciiDigit(normalized[2]) && char.IsAsciiDigit(normalized[3]);

    /// <summary>ISO 13616 mod-97: move the first four characters to the end, map A–Z to 10–35, the number mod 97 must be 1.</summary>
    public static bool IbanChecksumOk(string normalized)
    {
        var rearranged = normalized[4..] + normalized[..4];
        var remainder = 0;
        foreach (var c in rearranged)
        {
            var value = char.IsAsciiDigit(c) ? c - '0' : c - 'A' + 10;
            remainder = value < 10 ? (remainder * 10 + value) % 97 : (remainder * 100 + value) % 97;
        }

        return remainder == 1;
    }
}
