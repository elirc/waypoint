using Waypoint.Domain.Common;
using Waypoint.Domain.Countries;

namespace Waypoint.Domain.Identity;

/// <summary>A client company — the tenant. Every <see cref="TenantEntity"/> points at one of these.</summary>
public sealed class Organization : Entity
{
    private Organization()
    {
    }

    public string Name { get; private set; } = "";

    public string LegalName { get; private set; } = "";

    /// <summary>Country of the client's headquarters (ISO 3166-1 alpha-2). Not restricted to EOR-supported countries.</summary>
    public string CountryCode { get; private set; } = "";

    /// <summary>The currency the client is billed in and sees totals in.</summary>
    public string BillingCurrency { get; private set; } = "USD";

    public string? BillingEmail { get; private set; }

    public string? TaxId { get; private set; }

    public string? Address { get; private set; }

    public static Organization Create(string name, string countryCode, string billingCurrency)
    {
        var org = new Organization();
        org.UpdateProfile(name, name, countryCode, billingCurrency, null, null, null);
        return org;
    }

    public void UpdateProfile(string name, string legalName, string countryCode, string billingCurrency, string? billingEmail, string? taxId, string? address)
    {
        Name = Guard.NotBlank(name, "Organization name", 120);
        LegalName = Guard.NotBlank(legalName, "Legal name", 200);
        var country = Guard.NotBlank(countryCode, "Country", 2).ToUpperInvariant();
        Guard.Against(country.Length != 2, "invalid_country", "Country must be a two-letter ISO code.");
        CountryCode = country;
        BillingCurrency = Currencies.Normalize(billingCurrency);
        BillingEmail = string.IsNullOrWhiteSpace(billingEmail) ? null : billingEmail.Trim();
        TaxId = string.IsNullOrWhiteSpace(taxId) ? null : taxId.Trim();
        Address = string.IsNullOrWhiteSpace(address) ? null : address.Trim();
    }
}

/// <summary>A login. One user can belong to several organizations through <see cref="Membership"/>.</summary>
public sealed class User : Entity
{
    public const int MaxFailedLogins = 5;
    public static readonly TimeSpan LockoutDuration = TimeSpan.FromMinutes(15);

    private User()
    {
    }

    /// <summary>Lower-cased, trimmed. Unique across the platform.</summary>
    public string Email { get; private set; } = "";

    public string FullName { get; private set; } = "";

    public string PasswordHash { get; private set; } = "";

    public bool IsPlatformAdmin { get; private set; }

    public int FailedLoginCount { get; private set; }

    public DateTimeOffset? LockedUntil { get; private set; }

    public DateTimeOffset? LastLoginAt { get; private set; }

    public static string NormalizeEmail(string? email) => (email ?? "").Trim().ToLowerInvariant();

    public static User Create(string email, string fullName, string passwordHash, bool isPlatformAdmin = false)
    {
        var normalized = NormalizeEmail(email);
        Guard.Against(normalized.Length is < 3 or > 254 || !normalized.Contains('@'), "invalid_email", "Enter a valid email address.");
        return new User
        {
            Email = normalized,
            FullName = Guard.NotBlank(fullName, "Full name", 120),
            PasswordHash = Guard.NotBlank(passwordHash, "Password hash", 500),
            IsPlatformAdmin = isPlatformAdmin,
        };
    }

    public bool IsLockedOut(DateTimeOffset now) => LockedUntil is { } until && until > now;

    public void RecordFailedLogin(DateTimeOffset now)
    {
        FailedLoginCount++;
        if (FailedLoginCount >= MaxFailedLogins)
        {
            LockedUntil = now + LockoutDuration;
            FailedLoginCount = 0;
        }
    }

    public void RecordSuccessfulLogin(DateTimeOffset now)
    {
        FailedLoginCount = 0;
        LockedUntil = null;
        LastLoginAt = now;
    }

    public void ChangePassword(string passwordHash) => PasswordHash = Guard.NotBlank(passwordHash, "Password hash", 500);

    public void Rename(string fullName) => FullName = Guard.NotBlank(fullName, "Full name", 120);
}

/// <summary>
/// A user's seat in an organization. Deliberately NOT tenant-filtered: login has to find a user's
/// memberships before any tenant is known. Every query on it must therefore filter explicitly.
/// </summary>
public sealed class Membership : Entity
{
    private Membership()
    {
    }

    public Guid UserId { get; private set; }

    public Guid OrganizationId { get; private set; }

    public OrgRole Role { get; private set; }

    /// <summary>Set when this login is also a worker (employee/contractor) of the organization.</summary>
    public Guid? WorkerId { get; private set; }

    /// <summary>Rotated whenever role or worker link changes, which invalidates existing sessions' cached claims.</summary>
    public string SecurityStamp { get; private set; } = NewStamp();

    public static Membership Create(Guid userId, Guid organizationId, OrgRole role, Guid? workerId = null) =>
        new() { UserId = userId, OrganizationId = organizationId, Role = role, WorkerId = workerId };

    public void ChangeRole(OrgRole role)
    {
        Guard.Against(Role == OrgRole.Owner, "owner_role_fixed", "The owner's role cannot be changed.");
        Guard.Against(role == OrgRole.Owner, "owner_role_fixed", "Ownership cannot be granted by changing a role.");
        Role = role;
        SecurityStamp = NewStamp();
    }

    /// <summary>Invalidates every session issued for this membership (sessions re-check the stamp every 30 seconds).</summary>
    public void RotateSecurityStamp() => SecurityStamp = NewStamp();

    public void LinkWorker(Guid? workerId)
    {
        WorkerId = workerId;
        SecurityStamp = NewStamp();
    }

    private static string NewStamp() => Guid.NewGuid().ToString("N");
}

/// <summary>An emailed, single-use, expiring invitation to join an organization.</summary>
public sealed class Invitation : TenantEntity
{
    public static readonly TimeSpan Lifetime = TimeSpan.FromDays(7);

    private Invitation()
    {
    }

    public string Email { get; private set; } = "";

    public string FullName { get; private set; } = "";

    public OrgRole Role { get; private set; }

    public Guid? WorkerId { get; private set; }

    /// <summary>SHA-256 of the token. The raw token only ever exists in the invitation link.</summary>
    public string TokenHash { get; private set; } = "";

    public DateTimeOffset ExpiresAt { get; private set; }

    public DateTimeOffset? AcceptedAt { get; private set; }

    public DateTimeOffset? RevokedAt { get; private set; }

    public Guid InvitedByUserId { get; private set; }

    public static Invitation Create(Guid organizationId, string email, string fullName, OrgRole role, Guid? workerId, string tokenHash, Guid invitedByUserId, DateTimeOffset now)
    {
        Guard.Against(role == OrgRole.Owner, "owner_role_fixed", "An organization has exactly one owner.");
        Guard.Against(role == OrgRole.Worker && workerId is null, "worker_required", "A worker invitation must point at a worker record.");
        return new Invitation
        {
            OrganizationId = organizationId,
            Email = User.NormalizeEmail(email),
            FullName = Guard.NotBlank(fullName, "Full name", 120),
            Role = role,
            WorkerId = workerId,
            TokenHash = tokenHash,
            ExpiresAt = now + Lifetime,
            InvitedByUserId = invitedByUserId,
        };
    }

    public bool IsPending(DateTimeOffset now) => AcceptedAt is null && RevokedAt is null && ExpiresAt > now;

    public void Accept(DateTimeOffset now)
    {
        Guard.Against(!IsPending(now), "invitation_invalid", "This invitation has expired or was already used.");
        AcceptedAt = now;
    }

    public void Revoke(DateTimeOffset now)
    {
        Guard.Against(AcceptedAt is not null, "invitation_used", "This invitation was already accepted.");
        RevokedAt ??= now;
    }
}

/// <summary>A machine credential for the public API. Acts with the permissions of <see cref="Role"/>.</summary>
public sealed class ApiKey : TenantEntity
{
    public const string TokenPrefix = "wp_live_";

    private ApiKey()
    {
    }

    public string Name { get; private set; } = "";

    /// <summary>First characters of the token, shown in the UI so a key can be recognised. Not a secret.</summary>
    public string DisplayPrefix { get; private set; } = "";

    /// <summary>SHA-256 of the full token. The token itself is shown once at creation and never stored.</summary>
    public string TokenHash { get; private set; } = "";

    public OrgRole Role { get; private set; }

    public Guid CreatedByUserId { get; private set; }

    public DateTimeOffset? LastUsedAt { get; private set; }

    public DateTimeOffset? RevokedAt { get; private set; }

    public static ApiKey Create(Guid organizationId, string name, string displayPrefix, string tokenHash, OrgRole role, Guid createdByUserId)
    {
        Guard.Against(role is OrgRole.Owner or OrgRole.Worker, "invalid_key_role", "API keys can act as Admin, HR, Finance or People manager.");
        return new ApiKey
        {
            OrganizationId = organizationId,
            Name = Guard.NotBlank(name, "Key name", 80),
            DisplayPrefix = displayPrefix,
            TokenHash = tokenHash,
            Role = role,
            CreatedByUserId = createdByUserId,
        };
    }

    public bool IsActive => RevokedAt is null;

    public void Revoke(DateTimeOffset now) => RevokedAt ??= now;

    public void Touch(DateTimeOffset now) => LastUsedAt = now;
}
