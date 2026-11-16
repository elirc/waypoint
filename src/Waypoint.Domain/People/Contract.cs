using System.Security.Cryptography;
using System.Text;
using Waypoint.Domain.Common;

namespace Waypoint.Domain.People;

public enum ContractKind
{
    /// <summary>Employment agreement between Waypoint's local entity and an EOR employee.</summary>
    Employment,
    /// <summary>Services agreement between the client and an independent contractor.</summary>
    Contractor,
}

public enum ContractStatus
{
    Draft,
    /// <summary>Sent to the worker; waiting for their signature on the current version.</summary>
    AwaitingSignature,
    /// <summary>The worker signed; waiting for the company's signature.</summary>
    AwaitingCountersignature,
    /// <summary>Both parties signed the current version.</summary>
    Active,
    Terminated,
}

public enum SignerRole
{
    Worker,
    Company,
}

public sealed record ContractSent(Guid ContractId, Guid WorkerId, int Version) : IDomainEvent
{
    public string EventType => "contract.sent";
}

public sealed record ContractSigned(Guid ContractId, Guid WorkerId, int Version) : IDomainEvent
{
    public string EventType => "contract.signed";
}

public sealed record ContractActivated(Guid ContractId, Guid WorkerId, int Version) : IDomainEvent
{
    public string EventType => "contract.activated";
}

public sealed record ContractAmended(Guid ContractId, Guid WorkerId, int Version) : IDomainEvent
{
    public string EventType => "contract.amended";
}

public sealed record ContractTerminated(Guid ContractId, Guid WorkerId) : IDomainEvent
{
    public string EventType => "contract.terminated";
}

/// <summary>
/// The agreement with one worker. The state machine lives here (rule 7); the text lives in immutable
/// <see cref="ContractVersion"/> rows and the proof of signing in immutable <see cref="ContractSignature"/> rows.
/// <para>
/// Two version numbers on purpose: <see cref="CurrentVersion"/> is the newest text, <see cref="ActiveVersion"/> is
/// the newest text BOTH parties signed. While an amendment is out for signature they differ, and the old terms stay in force.
/// </para>
/// </summary>
public sealed class Contract : TenantEntity
{
    private Contract()
    {
    }

    public Guid WorkerId { get; private set; }

    public ContractKind Kind { get; private set; }

    public ContractStatus Status { get; private set; }

    public int CurrentVersion { get; private set; }

    /// <summary>0 until the first version is fully signed.</summary>
    public int ActiveVersion { get; private set; }

    public int ProbationDays { get; private set; }

    public int NoticePeriodDays { get; private set; }

    public int PaidLeaveDays { get; private set; }

    public string? ScopeOfWork { get; private set; }

    public DateTimeOffset? SentAt { get; private set; }

    public DateTimeOffset? WorkerSignedAt { get; private set; }

    public DateTimeOffset? ActivatedAt { get; private set; }

    public DateTimeOffset? TerminatedAt { get; private set; }

    public string? TerminationReason { get; private set; }

    public static Contract Draft(Guid organizationId, Guid workerId, ContractKind kind, ContractTerms terms)
    {
        var contract = new Contract
        {
            OrganizationId = organizationId,
            WorkerId = workerId,
            Kind = kind,
            Status = ContractStatus.Draft,
            CurrentVersion = 1,
        };
        contract.ApplyTerms(terms);
        return contract;
    }

    /// <summary>A method, not a property: EF would otherwise try to map the record as a navigation.</summary>
    public ContractTerms GetTerms() => new(ProbationDays, NoticePeriodDays, PaidLeaveDays, ScopeOfWork);

    /// <summary>True when some version has been signed by both parties and the agreement has not been terminated.</summary>
    public bool IsInForce() => ActiveVersion > 0 && Status != ContractStatus.Terminated;

    /// <summary>True when the worker has signed the CURRENT version (the company may still need to countersign).</summary>
    public bool IsSignedByWorker() => Status is ContractStatus.AwaitingCountersignature or ContractStatus.Active;

    public void Send(DateTimeOffset now)
    {
        Guard.Against(Status != ContractStatus.Draft, "invalid_transition", $"Cannot send a contract that is {Describe(Status)}.");
        Status = ContractStatus.AwaitingSignature;
        SentAt = now;
        Raise(new ContractSent(Id, WorkerId, CurrentVersion));
    }

    public void RecordWorkerSignature(DateTimeOffset now)
    {
        Guard.Against(Status != ContractStatus.AwaitingSignature, "invalid_transition", $"This contract is {Describe(Status)}; there is nothing to sign.");
        Status = ContractStatus.AwaitingCountersignature;
        WorkerSignedAt = now;
        Raise(new ContractSigned(Id, WorkerId, CurrentVersion));
    }

    public void Countersign(DateTimeOffset now)
    {
        Guard.Against(Status != ContractStatus.AwaitingCountersignature, "invalid_transition", $"Cannot countersign a contract that is {Describe(Status)}.");
        Status = ContractStatus.Active;
        ActiveVersion = CurrentVersion;
        ActivatedAt = now;
        Raise(new ContractActivated(Id, WorkerId, CurrentVersion));
    }

    /// <summary>
    /// Replaces the current text with a new version. A draft stays a draft; anything already sent goes back to the
    /// worker for signature, because a signature covers exactly one text (its hash) and that text just changed.
    /// </summary>
    /// <returns>The new version number.</returns>
    public int Amend(ContractTerms terms, DateTimeOffset now)
    {
        Guard.Against(Status == ContractStatus.Terminated, "invalid_transition", "A terminated contract cannot be amended.");
        ApplyTerms(terms);
        CurrentVersion++;
        WorkerSignedAt = null;
        if (Status != ContractStatus.Draft)
        {
            Status = ContractStatus.AwaitingSignature;
            SentAt = now;
        }

        Raise(new ContractAmended(Id, WorkerId, CurrentVersion));
        return CurrentVersion;
    }

    public void Terminate(DateTimeOffset now, string reason)
    {
        Guard.Against(Status == ContractStatus.Terminated, "invalid_transition", "This contract is already terminated.");
        Status = ContractStatus.Terminated;
        TerminatedAt = now;
        TerminationReason = Guard.NotBlank(reason, "Reason", 500);
        Raise(new ContractTerminated(Id, WorkerId));
    }

    private void ApplyTerms(ContractTerms terms)
    {
        Guard.Against(terms.ProbationDays < 0 || terms.NoticePeriodDays < 0 || terms.PaidLeaveDays < 0, "invalid_terms", "Contract terms cannot be negative.");
        ProbationDays = terms.ProbationDays;
        NoticePeriodDays = terms.NoticePeriodDays;
        PaidLeaveDays = terms.PaidLeaveDays;
        ScopeOfWork = string.IsNullOrWhiteSpace(terms.ScopeOfWork) ? null : Guard.NotBlank(terms.ScopeOfWork, "Scope of work", 2000);
    }

    private static string Describe(ContractStatus status) => status switch
    {
        ContractStatus.AwaitingSignature => "awaiting the worker's signature",
        ContractStatus.AwaitingCountersignature => "awaiting countersignature",
        _ => status.ToString().ToLowerInvariant(),
    };
}

/// <summary>
/// One immutable text of a contract. There are no methods that change it: an amendment is a NEW row.
/// <see cref="ContentHash"/> is SHA-256 of <see cref="Body"/>; signatures store the same hash, which is what ties
/// "this person signed" to "this exact text".
/// </summary>
public sealed class ContractVersion : TenantEntity
{
    private ContractVersion()
    {
    }

    public Guid ContractId { get; private set; }

    public Guid WorkerId { get; private set; }

    public int VersionNumber { get; private set; }

    /// <summary>Which template (and template revision) produced the body, e.g. <c>employment-v1</c>.</summary>
    public string TemplateKey { get; private set; } = "";

    public string Body { get; private set; } = "";

    public string ContentHash { get; private set; } = "";

    /// <summary>What changed compared with the previous version ("Initial agreement", "Salary change to …").</summary>
    public string ChangeSummary { get; private set; } = "";

    public string CreatedByName { get; private set; } = "";

    public static ContractVersion Create(Contract contract, int versionNumber, string templateKey, string body, string changeSummary, string createdByName)
    {
        var text = Guard.NotBlank(body, "Contract body", 200_000);
        return new ContractVersion
        {
            OrganizationId = contract.OrganizationId,
            ContractId = contract.Id,
            WorkerId = contract.WorkerId,
            VersionNumber = versionNumber,
            TemplateKey = Guard.NotBlank(templateKey, "Template", 60),
            Body = text,
            ContentHash = Hash(text),
            ChangeSummary = Guard.NotBlank(changeSummary, "Change summary", 300),
            CreatedByName = createdByName.Length > 160 ? createdByName[..160] : createdByName,
        };
    }

    public static string Hash(string body) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(body)));
}

/// <summary>
/// Evidence that one party agreed to one version: who (login + the name they typed), when, from where, and the hash
/// of the text they were shown. Immutable — no public mutators — and unique per (version, role).
/// </summary>
public sealed class ContractSignature : TenantEntity
{
    private ContractSignature()
    {
    }

    public Guid ContractId { get; private set; }

    public Guid ContractVersionId { get; private set; }

    public int VersionNumber { get; private set; }

    public SignerRole Role { get; private set; }

    public Guid SignerUserId { get; private set; }

    /// <summary>The name the signer typed as their signature.</summary>
    public string SignerName { get; private set; } = "";

    public DateTimeOffset SignedAt { get; private set; }

    public string IpAddress { get; private set; } = "";

    public string? UserAgent { get; private set; }

    public string ContentHash { get; private set; } = "";

    /// <param name="presentedHash">The hash of the text the signer was looking at. If the contract changed since they loaded the page, signing fails.</param>
    public static ContractSignature Create(ContractVersion version, SignerRole role, Guid signerUserId, string typedName, DateTimeOffset now, string? ipAddress, string? userAgent, string? presentedHash)
    {
        Guard.Against(!string.Equals(presentedHash, version.ContentHash, StringComparison.Ordinal), "document_changed", "The contract changed after you opened it. Reload the page and read the current version before signing.");
        return new ContractSignature
        {
            OrganizationId = version.OrganizationId,
            ContractId = version.ContractId,
            ContractVersionId = version.Id,
            VersionNumber = version.VersionNumber,
            Role = role,
            SignerUserId = signerUserId,
            SignerName = Guard.NotBlank(typedName, "Signature name", 160),
            SignedAt = now,
            IpAddress = string.IsNullOrWhiteSpace(ipAddress) ? "unknown" : ipAddress.Length > 64 ? ipAddress[..64] : ipAddress,
            UserAgent = string.IsNullOrWhiteSpace(userAgent) ? null : userAgent.Length > 300 ? userAgent[..300] : userAgent,
            ContentHash = version.ContentHash,
        };
    }

    /// <summary>"Aiko  Tanaka" and "aiko tanaka" are the same typed name; anything else is not this person's signature.</summary>
    public static bool NameMatches(string? typed, string expected)
    {
        static string Normalize(string? value) => string.Join(' ', (value ?? "").Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)).ToUpperInvariant();
        return Normalize(typed).Length > 0 && Normalize(typed) == Normalize(expected);
    }
}
