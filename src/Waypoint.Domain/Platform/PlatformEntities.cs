using Waypoint.Domain.Common;

namespace Waypoint.Domain.Platform;

/// <summary>An in-app notification for one user in one organization.</summary>
public sealed class Notification : TenantEntity
{
    private Notification()
    {
    }

    public Guid UserId { get; private set; }

    public string Title { get; private set; } = "";

    public string Body { get; private set; } = "";

    /// <summary>App-relative link the notification opens, e.g. <c>/payroll/runs/…</c>.</summary>
    public string? Link { get; private set; }

    public DateTimeOffset? ReadAt { get; private set; }

    public static Notification Create(Guid organizationId, Guid userId, string title, string body, string? link) => new()
    {
        OrganizationId = organizationId,
        UserId = userId,
        Title = Guard.NotBlank(title, "Title", 160),
        Body = body.Length > 1000 ? body[..1000] : body,
        Link = link is { Length: > 0 } && link.StartsWith('/') && !link.StartsWith("//", StringComparison.Ordinal) ? link : null,
    };

    public void MarkRead(DateTimeOffset now) => ReadAt ??= now;
}

/// <summary>Append-only record of who did what. Written in the same transaction as the change it describes.</summary>
public sealed class AuditEntry : TenantEntity
{
    private AuditEntry()
    {
    }

    public Guid? ActorUserId { get; private set; }

    /// <summary>Human-readable actor captured at write time ("Ada Lovelace", "API key: payroll-sync", "system").</summary>
    public string ActorName { get; private set; } = "";

    /// <summary>Dotted verb, e.g. <c>worker.created</c>, <c>payroll_run.approved</c>.</summary>
    public string Action { get; private set; } = "";

    public string EntityType { get; private set; } = "";

    public Guid EntityId { get; private set; }

    public string Summary { get; private set; } = "";

    /// <summary>Optional JSON detail (before/after values). Never put secrets or full documents in here.</summary>
    public string? DataJson { get; private set; }

    public DateTimeOffset OccurredAt { get; private set; }

    public static AuditEntry Create(Guid organizationId, Guid? actorUserId, string actorName, string action, string entityType, Guid entityId, string summary, string? dataJson, DateTimeOffset now) => new()
    {
        OrganizationId = organizationId,
        ActorUserId = actorUserId,
        ActorName = actorName,
        Action = action,
        EntityType = entityType,
        EntityId = entityId,
        Summary = summary.Length > 500 ? summary[..500] : summary,
        DataJson = dataJson,
        OccurredAt = now,
    };
}

/// <summary>
/// A domain event waiting to be delivered. Inserted in the same transaction as the aggregate change
/// (so an event exists if and only if the change committed) and dispatched afterwards, at least once.
/// </summary>
public sealed class OutboxMessage
{
    public const int MaxAttempts = 8;

    private OutboxMessage()
    {
    }

    public Guid Id { get; private set; } = Guid.CreateVersion7();

    public Guid? OrganizationId { get; private set; }

    /// <summary>
    /// Order within the transaction that raised it. Events from one SaveChanges share <see cref="OccurredAt"/>, a
    /// version-7 Guid is only time-ordered to the millisecond, and EF Core inserts rows sorted by key rather than in
    /// the order they were added — so neither the id nor a database identity column can say which came first. This can.
    /// </summary>
    public int Position { get; private set; }

    public string EventType { get; private set; } = "";

    public string PayloadJson { get; private set; } = "";

    public DateTimeOffset OccurredAt { get; private set; }

    public DateTimeOffset? ProcessedAt { get; private set; }

    public int Attempts { get; private set; }

    public DateTimeOffset NextAttemptAt { get; private set; }

    public string? LastError { get; private set; }

    public bool IsDead => ProcessedAt is null && Attempts >= MaxAttempts;

    public static OutboxMessage Create(Guid? organizationId, string eventType, string payloadJson, DateTimeOffset now, int position = 0) => new()
    {
        Position = position,
        OrganizationId = organizationId,
        EventType = eventType,
        PayloadJson = payloadJson,
        OccurredAt = now,
        NextAttemptAt = now,
    };

    public void MarkProcessed(DateTimeOffset now)
    {
        ProcessedAt = now;
        LastError = null;
    }

    public void MarkFailed(string error, DateTimeOffset now)
    {
        Attempts++;
        LastError = error.Length > 2000 ? error[..2000] : error;
        // Exponential backoff: 10s, 20s, 40s … capped at one hour.
        NextAttemptAt = now + TimeSpan.FromSeconds(Math.Min(3600, 10 * Math.Pow(2, Attempts - 1)));
    }

    /// <summary>
    /// Operator action (Manage module, /admin): gives a dead letter a fresh set of attempts, starting now.
    /// The last error is kept so the next failure can be compared with it.
    /// </summary>
    public void Requeue(DateTimeOffset now)
    {
        Guard.Against(ProcessedAt is not null, "already_processed", "This message was already delivered.");
        Guard.Against(!IsDead, "not_dead", "Only a dead letter can be retried; this message is still being attempted.");
        Attempts = 0;
        NextAttemptAt = now;
    }
}

/// <summary>
/// Metadata for an uploaded or generated file. The bytes live in <c>IFileStorage</c>.
/// Access rule: same organization AND (the file's owner worker OR a holder of <see cref="RequiredPermission"/>).
/// </summary>
public sealed class StoredFile : TenantEntity
{
    public const long MaxBytes = 10 * 1024 * 1024;

    public static readonly IReadOnlySet<string> AllowedContentTypes = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "application/pdf", "image/png", "image/jpeg", "text/plain", "text/csv", "text/html",
    };

    /// <summary>
    /// What people may UPLOAD as evidence (receipts, identity documents, invoice attachments). Narrower than
    /// <see cref="AllowedContentTypes"/>, which also covers files the system generates (CSV exports, HTML contracts).
    /// </summary>
    public static readonly IReadOnlySet<string> UploadableDocumentTypes = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "application/pdf", "image/png", "image/jpeg",
    };

    private StoredFile()
    {
    }

    public string FileName { get; private set; } = "";

    public string ContentType { get; private set; } = "";

    public long SizeBytes { get; private set; }

    /// <summary>Opaque key understood by the storage backend. Never derived from user input.</summary>
    public string StorageKey { get; private set; } = "";

    /// <summary>What the file is, e.g. <c>worker_document</c>, <c>expense_receipt</c>, <c>payslip</c>.</summary>
    public string Purpose { get; private set; } = "";

    public Guid? OwnerWorkerId { get; private set; }

    public string RequiredPermission { get; private set; } = "";

    public Guid? UploadedByUserId { get; private set; }

    public static StoredFile Create(Guid organizationId, string fileName, string contentType, long sizeBytes, string storageKey, string purpose, Guid? ownerWorkerId, string requiredPermission, Guid? uploadedByUserId)
    {
        Guard.Against(sizeBytes <= 0, "empty_file", "The file is empty.");
        Guard.Against(sizeBytes > MaxBytes, "file_too_large", "Files can be at most 10 MB.");
        Guard.Against(!AllowedContentTypes.Contains(contentType), "file_type_not_allowed", "Only PDF, PNG, JPEG, CSV and text files are accepted.");
        var safeName = Path.GetFileName(Guard.NotBlank(fileName, "File name", 255));
        return new StoredFile
        {
            OrganizationId = organizationId,
            FileName = safeName,
            ContentType = contentType.ToLowerInvariant(),
            SizeBytes = sizeBytes,
            StorageKey = storageKey,
            Purpose = Guard.NotBlank(purpose, "Purpose", 60),
            OwnerWorkerId = ownerWorkerId,
            RequiredPermission = Guard.NotBlank(requiredPermission, "Required permission", 60),
            UploadedByUserId = uploadedByUserId,
        };
    }
}
